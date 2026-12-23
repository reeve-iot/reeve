using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Auditing;
using Reeve.Application.Common;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins.OAuth;

internal sealed partial class PluginOAuthRefresh(
    ReeveDbContext db,
    PluginOAuthClientTokenStore tokenStore,
    IRemoteOAuthRefreshContexts contexts,
    IHttpClientFactory httpClients,
    OAuthReauthAlert reauthAlert,
    IAuditWriter audit,
    IOptions<PluginOAuthOptions> options,
    TimeProvider time,
    ILogger<PluginOAuthRefresh> logger)
{
    public const string ClientName = "oauth-token-refresh";

    private const int MaxReasonLength = 100;
    private const int DefaultLifetimeSeconds = 3600;

    public async Task<OAuthFreshness> EnsureFreshAsync(Guid instanceId, bool force, CancellationToken stopping)
    {
        var row = await db.OAuthClientTokens.AsNoTracking()
            .SingleOrDefaultAsync(token => token.PluginInstanceId == instanceId, stopping);
        if (row is null)
        {
            return new OAuthFreshness.SignInRequired();
        }

        string? refreshToken;
        try
        {
            refreshToken = tokenStore.Decrypt(row).RefreshToken;
        }
        catch (CryptographicException)
        {
            LogUnreadable(logger, instanceId);
            return await RequireSignInAsync(row, clearRefreshToken: false, "unreadable_tokens");
        }

        if (options.Value.IsFresh(row.ExpiresAt, time) && (!force || refreshToken is null))
        {
            return new OAuthFreshness.Fresh();
        }

        if (refreshToken is null)
        {
            await reauthAlert.RaiseAsync(instanceId, stopping);
            return new OAuthFreshness.SignInRequired();
        }

        if (await contexts.ReadAsync(instanceId, stopping) is not { } context)
        {
            return new OAuthFreshness.InstanceNotRunning();
        }

        stopping.ThrowIfCancellationRequested();
        return await AskProviderAsync(row, refreshToken, context);
    }

    private async Task<OAuthFreshness> AskProviderAsync(OAuthClientTokenRecord row, string refreshToken, OAuthRefreshContext context)
    {
        var instanceId = row.PluginInstanceId;
        HttpStatusCode status;
        string body;
        try
        {
            (status, body) = await SendAsync(refreshToken, context);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogUnreachable(logger, exception, instanceId);
            return new OAuthFreshness.ProviderUnreachable();
        }

        if (status is HttpStatusCode.TooManyRequests || (int)status >= 500)
        {
            LogUnavailable(logger, instanceId, (int)status);
            return new OAuthFreshness.ProviderUnreachable();
        }

        var answer = Parse(body);
        if (status is HttpStatusCode.BadRequest && answer?.Error == "invalid_grant")
        {
            LogInvalidGrant(logger, instanceId);
            return await RequireSignInAsync(row, clearRefreshToken: true, "invalid_grant");
        }

        if ((int)status is >= 200 and < 300 && !string.IsNullOrWhiteSpace(answer?.AccessToken))
        {
            return await SaveAsync(row, answer);
        }

        var reason = ReasonOf(status, answer);
        LogRefused(logger, instanceId, (int)status, LogValue.Safe(reason));
        return new OAuthFreshness.Refused(reason);
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(string refreshToken, OAuthRefreshContext context)
    {
        using var client = httpClients.CreateClient(ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, context.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["client_id"] = context.ClientId,
                ["client_secret"] = context.ClientSecret,
            }),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, CancellationToken.None);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(CancellationToken.None));
    }

    private async Task<OAuthFreshness> SaveAsync(OAuthClientTokenRecord row, ProviderAnswer answer)
    {
        var instanceId = row.PluginInstanceId;
        var now = time.GetUtcNow();
        var access = tokenStore.Encrypt(answer.AccessToken!);
        var refresh = string.IsNullOrEmpty(answer.RefreshToken) ? row.RefreshTokenEncrypted : tokenStore.Encrypt(answer.RefreshToken);
        var expiresAt = now.AddSeconds(answer.ExpiresIn > 0 ? answer.ExpiresIn : DefaultLifetimeSeconds);
        var scope = string.IsNullOrEmpty(answer.Scope) ? row.ScopeSpaceSeparated : answer.Scope;
        var saved = await AsRead(row).ExecuteUpdateAsync(
            token => token
                .SetProperty(entity => entity.AccessTokenEncrypted, access)
                .SetProperty(entity => entity.RefreshTokenEncrypted, refresh)
                .SetProperty(entity => entity.ExpiresAt, expiresAt)
                .SetProperty(entity => entity.ScopeSpaceSeparated, scope)
                .SetProperty(entity => entity.UpdatedAtUtc, now),
            CancellationToken.None);
        if (saved == 0)
        {
            LogOvertaken(logger, instanceId);
            return new OAuthFreshness.Fresh();
        }

        if (await SetRequiresReauthAsync(instanceId, required: false, now))
        {
            await audit.WriteAsync(
                new AuditEntry(null, "plugin.oauth.reauth_cleared", "PluginInstance", instanceId, new { reason = "refresh_succeeded" }),
                CancellationToken.None);
        }

        await reauthAlert.ClearAsync(instanceId, CancellationToken.None);
        return new OAuthFreshness.Fresh();
    }

    private async Task<OAuthFreshness> RequireSignInAsync(OAuthClientTokenRecord row, bool clearRefreshToken, string reason)
    {
        var instanceId = row.PluginInstanceId;
        var now = time.GetUtcNow();
        var refresh = clearRefreshToken ? null : row.RefreshTokenEncrypted;
        bool flagged;
        await using (var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None))
        {
            var marked = await AsRead(row).ExecuteUpdateAsync(
                token => token
                    .SetProperty(entity => entity.RefreshTokenEncrypted, refresh)
                    .SetProperty(entity => entity.UpdatedAtUtc, now),
                CancellationToken.None);
            if (marked == 0)
            {
                LogOvertaken(logger, instanceId);
                return new OAuthFreshness.Fresh();
            }

            flagged = await SetRequiresReauthAsync(instanceId, required: true, now);
            await transaction.CommitAsync(CancellationToken.None);
        }

        await reauthAlert.RaiseAsync(instanceId, CancellationToken.None);
        if (flagged)
        {
            await audit.WriteAsync(
                new AuditEntry(null, "plugin.oauth.reauth_required", "PluginInstance", instanceId, new { reason }),
                CancellationToken.None);
        }

        return new OAuthFreshness.SignInRequired();
    }

    private IQueryable<OAuthClientTokenRecord> AsRead(OAuthClientTokenRecord row) =>
        db.OAuthClientTokens.Where(token => token.PluginInstanceId == row.PluginInstanceId
            && token.AccessTokenEncrypted == row.AccessTokenEncrypted
            && token.RefreshTokenEncrypted == row.RefreshTokenEncrypted);

    private async Task<bool> SetRequiresReauthAsync(Guid instanceId, bool required, DateTimeOffset now) =>
        await db.PluginInstances
            .Where(instance => instance.Id == instanceId && instance.RequiresReauth != required)
            .ExecuteUpdateAsync(
                instance => instance
                    .SetProperty(entity => entity.RequiresReauth, required)
                    .SetProperty(entity => entity.UpdatedAtUtc, now),
                CancellationToken.None) > 0;

    private static ProviderAnswer? Parse(string body)
    {
        try
        {
            return JsonSerializer.Deserialize<ProviderAnswer>(body, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ReasonOf(HttpStatusCode status, ProviderAnswer? answer)
    {
        if (string.IsNullOrWhiteSpace(answer?.Error))
        {
            return $"HTTP {(int)status} without a usable answer";
        }

        return answer.Error.Length > MaxReasonLength ? answer.Error[..MaxReasonLength] : answer.Error;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The stored sign-in of plugin instance {InstanceId} cannot be decrypted. Someone has to sign in again.")]
    private static partial void LogUnreadable(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The provider of plugin instance {InstanceId} could not be reached to refresh its sign-in.")]
    private static partial void LogUnreachable(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The provider of plugin instance {InstanceId} answered the refresh of its sign-in with HTTP {Status} and is treated as unreachable.")]
    private static partial void LogUnavailable(ILogger logger, Guid instanceId, int status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The provider of plugin instance {InstanceId} no longer accepts its refresh token (invalid_grant). Someone has to sign in again.")]
    private static partial void LogInvalidGrant(ILogger logger, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The provider of plugin instance {InstanceId} refused to refresh its sign-in with HTTP {Status}: {Reason}")]
    private static partial void LogRefused(ILogger logger, Guid instanceId, int status, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The sign-in of plugin instance {InstanceId} was replaced while its refresh was running. The newer one stays.")]
    private static partial void LogOvertaken(ILogger logger, Guid instanceId);

    private sealed record ProviderAnswer(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("scope")] string? Scope,
        [property: JsonPropertyName("error")] string? Error);
}
