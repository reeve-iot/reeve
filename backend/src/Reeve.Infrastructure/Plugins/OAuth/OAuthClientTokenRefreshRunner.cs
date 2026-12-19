using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.OAuth;

public sealed class OAuthClientTokenRefreshRunner(
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    IOptions<PluginOAuthOptions> options,
    ISafeModeState safeModeState,
    OAuthReauthAlert reauthAlert,
    IRemoteOAuthRefreshContexts remoteContexts,
    ILogger<OAuthClientTokenRefreshRunner> logger)
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public const string RefreshClientName = "oauth-token-refresh";

    private readonly PluginOAuthOptions opts = options.Value;
    private readonly ConcurrentDictionary<Guid, int> failureCounter = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> lastAttemptUtc = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> rowSeenAtVersion = new();
    private readonly ConcurrentDictionary<Guid, byte> undecryptableRows = new();

    public async Task RefreshDueTokensAsync(OwnedContext owner, CancellationToken cancellationToken)
    {
        if (safeModeState.IsActive)
        {
            logger.LogInformation("Safe mode is active. OAuth token refresh is idle.");
            return;
        }

        await reauthAlert.RaiseOutstandingAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var refreshThreshold = now.AddSeconds(opts.RefreshAheadSeconds);

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var tokenStore = scope.ServiceProvider.GetRequiredService<PluginOAuthClientTokenStore>();

        var due = await db.OAuthClientTokens
            .AsNoTracking()
            .Where(t => t.ExpiresAt <= refreshThreshold && t.RefreshTokenEncrypted != null)
            .ToListAsync(cancellationToken);

        foreach (var record in due)
        {
            if (cancellationToken.IsCancellationRequested) break;

            if (!ShouldAttempt(record, now)) continue;

            await RefreshRecordAsync(owner, record, db, tokenStore, scope.ServiceProvider, cancellationToken);
        }
    }

    private bool ShouldAttempt(OAuthClientTokenRecord record, DateTimeOffset now)
    {
        if (rowSeenAtVersion.TryGetValue(record.PluginInstanceId, out var seen) && seen != record.UpdatedAtUtc)
        {
            failureCounter.TryRemove(record.PluginInstanceId, out _);
            undecryptableRows.TryRemove(record.PluginInstanceId, out _);
        }
        rowSeenAtVersion[record.PluginInstanceId] = record.UpdatedAtUtc;
        if (undecryptableRows.ContainsKey(record.PluginInstanceId))
        {
            return false;
        }

        if (lastAttemptUtc.TryGetValue(record.PluginInstanceId, out var last)
            && now - last < TimeSpan.FromSeconds(opts.MinSecondsBetweenRefreshAttempts))
        {
            return false;
        }
        lastAttemptUtc[record.PluginInstanceId] = now;
        return true;
    }

    private async Task RefreshRecordAsync(
        OwnedContext owner,
        OAuthClientTokenRecord record,
        ReeveDbContext db,
        PluginOAuthClientTokenStore tokenStore,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        try
        {
            await TryRefreshAsync(owner, record.PluginInstanceId, tokenStore, cancellationToken);
        }
        catch (CryptographicException)
        {
            logger.LogWarning("The OAuth tokens of plugin instance {InstanceId} cannot be decrypted.", record.PluginInstanceId);
            var flagWritten = await HandleTransientFailureAsync(owner, record, db,
                services.GetRequiredService<IAuditWriter>(), cancellationToken);
            if (flagWritten && failureCounter.GetValueOrDefault(record.PluginInstanceId) >= opts.MaxTransientRefreshFailures)
            {
                undecryptableRows[record.PluginInstanceId] = 0;
            }
        }
        catch (Exception ex) when (ex is not OwnershipLostException
            && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex, "OAuth refresh failed for plugin instance {InstanceId}.", record.PluginInstanceId);
            await HandleTransientFailureAsync(owner, record, db,
                services.GetRequiredService<IAuditWriter>(), cancellationToken);
        }
    }

    private async Task TryRefreshAsync(OwnedContext owner, Guid pluginInstanceId, PluginOAuthClientTokenStore tokenStore, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var auditWriter = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
        var record = await PluginOAuthClientTokenStore.LoadRawAsync(pluginInstanceId, db, cancellationToken);
        if (record is null || record.RefreshTokenEncrypted is null)
        {
            return;
        }

        var tokens = tokenStore.Decrypt(record);
        if (tokens.RefreshToken is null) return;

        var refreshContext = await ReadRefreshContextAsync(pluginInstanceId, cancellationToken);
        if (refreshContext is null)
        {
            logger.LogWarning("No OAuth refresh context known for plugin instance {InstanceId}. Skipping.", pluginInstanceId);
            return;
        }

        var client = httpClientFactory.CreateClient(RefreshClientName);
        client.Timeout = TimeSpan.FromSeconds(10);
        var form = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = tokens.RefreshToken,
            ["client_id"] = refreshContext.ClientId,
            ["client_secret"] = refreshContext.ClientSecret,
        };

        owner.EnsureOwner();
        HttpResponseMessage response;
        string body;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, refreshContext.TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(form),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            response = await client.SendAsync(request, CancellationToken.None);
            body = await response.Content.ReadAsStringAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "OAuth refresh transport failure for plugin instance {InstanceId}.", pluginInstanceId);
            await HandleTransientFailureAsync(owner, record, db, auditWriter, cancellationToken);
            return;
        }

        try
        {
            if (response.IsSuccessStatusCode)
            {
                var parsed = JsonSerializer.Deserialize<RefreshResponse>(body, JsonOpts);
                if (parsed is null || string.IsNullOrWhiteSpace(parsed.AccessToken))
                {
                    logger.LogWarning("OAuth refresh response missing access_token for plugin instance {InstanceId}.", pluginInstanceId);
                    await HandleTransientFailureAsync(owner, record, db, auditWriter, cancellationToken);
                    return;
                }
                await HandleSuccessAsync(record, parsed, tokenStore, db, auditWriter);
            }
            else if (response.StatusCode == HttpStatusCode.BadRequest && IsInvalidGrant(body))
            {
                logger.LogWarning("OAuth refresh returned invalid_grant for plugin instance {InstanceId}. Setting RequiresReauth.", pluginInstanceId);
                await HandleInvalidGrantAsync(owner, record, db, auditWriter, cancellationToken);
            }
            else
            {
                logger.LogWarning("OAuth refresh failed with status {Status} for plugin instance {InstanceId}.", response.StatusCode, pluginInstanceId);
                await HandleTransientFailureAsync(owner, record, db, auditWriter, cancellationToken);
            }
        }
        finally
        {
            response.Dispose();
        }
    }

    private async Task HandleSuccessAsync(
        OAuthClientTokenRecord record,
        RefreshResponse parsed,
        PluginOAuthClientTokenStore tokenStore,
        ReeveDbContext db,
        IAuditWriter auditWriter)
    {
        var now = DateTimeOffset.UtcNow;
        var newExpires = now.AddSeconds(parsed.ExpiresIn > 0 ? parsed.ExpiresIn : 3600);
        var newAccessEncrypted = tokenStore.Encrypt(parsed.AccessToken);
        var newRefreshEncrypted = string.IsNullOrEmpty(parsed.RefreshToken) ? null : tokenStore.Encrypt(parsed.RefreshToken);
        var scope = string.IsNullOrEmpty(parsed.Scope) ? record.ScopeSpaceSeparated : parsed.Scope;

        record.Update(newAccessEncrypted, newRefreshEncrypted, newExpires, scope, now, preserveRefreshTokenIfNull: true);

        var instance = await db.PluginInstances.FirstOrDefaultAsync(p => p.Id == record.PluginInstanceId, CancellationToken.None);
        var recovered = instance is not null && instance.RequiresReauth;
        if (recovered)
        {
            instance!.SetRequiresReauth(false, now);
        }
        await db.SaveChangesAsync(CancellationToken.None);
        failureCounter[record.PluginInstanceId] = 0;

        if (recovered)
        {
            await auditWriter.WriteAsync(new Reeve.Application.Auditing.AuditEntry(null, "plugin.oauth.reauth_cleared", "PluginInstance", record.PluginInstanceId,
                new { reason = "refresh_succeeded" }), CancellationToken.None);
            await reauthAlert.ClearAsync(record.PluginInstanceId, CancellationToken.None);
        }
    }

    private async Task HandleInvalidGrantAsync(
        OwnedContext owner,
        OAuthClientTokenRecord record,
        ReeveDbContext db,
        IAuditWriter auditWriter,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var instance = await db.PluginInstances.FirstOrDefaultAsync(p => p.Id == record.PluginInstanceId, cancellationToken);
        var alreadyFlagged = instance is not null && instance.RequiresReauth;

        record.ClearRefreshToken(now);
        if (instance is not null)
        {
            instance.SetRequiresReauth(true, now);
        }
        owner.EnsureOwner();
        await db.SaveChangesAsync(cancellationToken);
        failureCounter[record.PluginInstanceId] = 0;

        if (!alreadyFlagged)
        {
            owner.EnsureOwner();
            await auditWriter.WriteAsync(new Reeve.Application.Auditing.AuditEntry(null, "plugin.oauth.reauth_required", "PluginInstance", record.PluginInstanceId,
                new { reason = "invalid_grant" }), cancellationToken);
            await reauthAlert.RaiseAsync(record.PluginInstanceId, cancellationToken);
        }
    }

    private async Task<bool> HandleTransientFailureAsync(
        OwnedContext owner,
        OAuthClientTokenRecord record,
        ReeveDbContext db,
        IAuditWriter auditWriter,
        CancellationToken cancellationToken)
    {
        var pluginInstanceId = record.PluginInstanceId;
        var count = failureCounter.AddOrUpdate(pluginInstanceId, 1, static (_, v) => v + 1);
        if (count < opts.MaxTransientRefreshFailures)
        {
            return true;
        }

        try
        {
            await FlagReauthAfterRepeatedFailureAsync(owner, pluginInstanceId, count, db, auditWriter, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OwnershipLostException
            && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            db.ChangeTracker.Clear();
            logger.LogWarning(ex, "Flagging plugin instance {InstanceId} for re-authorisation failed; the next failed attempt flags it again.", pluginInstanceId);
            return false;
        }
    }

    private async Task FlagReauthAfterRepeatedFailureAsync(
        OwnedContext owner,
        Guid pluginInstanceId,
        int count,
        ReeveDbContext db,
        IAuditWriter auditWriter,
        CancellationToken cancellationToken)
    {
        var instance = await db.PluginInstances.FirstOrDefaultAsync(p => p.Id == pluginInstanceId, cancellationToken);
        if (instance is null || instance.RequiresReauth)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        instance.SetRequiresReauth(true, now);
        owner.EnsureOwner();
        await db.SaveChangesAsync(cancellationToken);
        try
        {
            owner.EnsureOwner();
            await reauthAlert.RaiseAsync(pluginInstanceId, cancellationToken);
            await auditWriter.WriteAsync(new Reeve.Application.Auditing.AuditEntry(null, "plugin.oauth.reauth_required", "PluginInstance", pluginInstanceId,
                new { reason = "repeated_refresh_failure", failures = count }), cancellationToken);
        }
        catch (Exception ex) when (ex is not OwnershipLostException
            && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Plugin instance {InstanceId} is flagged for re-authorisation but its alert or audit row could not be written; an alert that was not raised is raised on the next pass.", pluginInstanceId);
        }
    }

    private async Task<OAuthRefreshContext?> ReadRefreshContextAsync(Guid pluginInstanceId, CancellationToken cancellationToken) =>
        remoteContexts.RunsInPool(pluginInstanceId)
            ? await remoteContexts.ReadAsync(pluginInstanceId, cancellationToken)
            : GetRefreshContext(pluginInstanceId);

    private static OAuthRefreshContext? GetRefreshContext(Guid pluginInstanceId)
    {
        PluginOAuthRefreshContexts.TryGet(pluginInstanceId, out var ctx);
        return ctx;
    }

    private static bool IsInvalidGrant(string body)
    {
        if (string.IsNullOrEmpty(body)) return false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
            {
                return string.Equals(err.GetString(), "invalid_grant", StringComparison.Ordinal);
            }
        }
        catch
        {
        }
        return false;
    }

    private sealed record RefreshResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("access_token")] public string AccessToken { get; init; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("refresh_token")] public string? RefreshToken { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("expires_in")] public int ExpiresIn { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("scope")] public string? Scope { get; init; }
    }
}
