using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Automations;
using Reeve.Application.Common;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed partial class WebhookTriggerService(
    ILogger<WebhookTriggerService> logger,
    IServiceScopeFactory scopeFactory,
    IHostApplicationLifetime appLifetime) : IWebhookTriggerService
{
    private const string WebhookTriggerTypeId = "Webhook";

    private readonly ConcurrentDictionary<string, (Guid OwnerUserId, string? Secret, Func<CancellationToken, Task> Callback)> _webhooks = new();

    private int _backgroundRuns;

    internal int BackgroundRunsForTests => Volatile.Read(ref _backgroundRuns);

    public void RegisterWebhook(string webhookId, Guid ownerUserId, string? secret, Func<CancellationToken, Task> callback)
    {
        _webhooks.AddOrUpdate(webhookId,
            (ownerUserId, secret, callback),
            (key, _) =>
            {
                logger.LogWarning("Webhook {WebhookId} already registered; overwriting existing callback.", LogValue.Safe(key));
                return (ownerUserId, secret, callback);
            });
    }

    public void UnregisterWebhook(string webhookId)
    {
        _webhooks.TryRemove(webhookId, out _);
    }

    public Task<Guid?> TriggerWebhookAsync(string webhookId, string? secret, string? body, IReadOnlyDictionary<string, string>? headers, string? sourceIp, CancellationToken cancellationToken = default) =>
        DispatchAsync(webhookId, secret, replayOwnerUserId: null, body, headers, sourceIp, cancellationToken);

    private async Task<Guid?> DispatchAsync(string webhookId, string? secret, Guid? replayOwnerUserId, string? body, IReadOnlyDictionary<string, string>? headers, string? sourceIp, CancellationToken cancellationToken)
    {
        if (_webhooks.TryGetValue(webhookId, out var entry))
        {
            if (replayOwnerUserId is { } owner && owner != entry.OwnerUserId)
                return null;

            return await ValidateAndDispatchAsync(webhookId, entry.OwnerUserId, replayOwnerUserId.HasValue ? null : entry.Secret, secret, body, headers, sourceIp, entry.Callback, cancellationToken);
        }

        var resolved = await ResolveWebhookFromStoreAsync(webhookId, cancellationToken);
        if (resolved is { } target && (replayOwnerUserId is null || replayOwnerUserId == target.OwnerUserId))
        {
            return await ValidateAndDispatchAsync(
                webhookId, target.OwnerUserId, replayOwnerUserId.HasValue ? null : target.Secret, secret, body, headers, sourceIp,
                _ => FireNotArmedHere(target), cancellationToken);
        }

        logger.LogWarning("Webhook {WebhookId} not found or not active.", LogValue.Safe(webhookId));
        return null;
    }

    private async Task<Guid?> ValidateAndDispatchAsync(
        string webhookId,
        Guid ownerUserId,
        string? expectedSecret,
        string? providedSecret,
        string? body,
        IReadOnlyDictionary<string, string>? headers,
        string? sourceIp,
        Func<CancellationToken, Task> callback,
        CancellationToken cancellationToken)
    {
        if (!SecretsMatch(expectedSecret, providedSecret))
        {
            logger.LogWarning("Webhook {WebhookId} was called from {SourceIp} with a missing or wrong secret; the call was refused and not stored.",
                LogValue.Safe(webhookId), LogValue.Safe(sourceIp));
            return null;
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            var safeWebhookId = LogValue.Safe(webhookId);
            LogWebhookAccepted(logger, safeWebhookId);
        }
        var invocationId = await LogInvocationAsync(ownerUserId, webhookId, headers, body, sourceIp, 202, null, cancellationToken);

        var backgroundToken = appLifetime.ApplicationStopping;
        Interlocked.Increment(ref _backgroundRuns);
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await callback(backgroundToken);
                }
                catch (OperationCanceledException) when (backgroundToken.IsCancellationRequested)
                {
                }
                catch (Exception ex) when (OfflineTargetRunFailure.Of(ex) is { } offline)
                {
                    logger.LogWarning("Background execution of webhook {WebhookId} failed at node {NodeId}: {Reason}",
                        LogValue.Safe(webhookId), offline.NodeId, offline.Message);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Background execution of webhook {WebhookId} failed.", LogValue.Safe(webhookId));
                }
            },
            backgroundToken).ContinueWith(
                static (_, state) => Interlocked.Decrement(ref ((WebhookTriggerService)state!)._backgroundRuns),
                this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        return invocationId;
    }

    private sealed record WebhookTriggerTarget(
        Guid AutomationId,
        Guid TriggerId,
        Guid OwnerUserId,
        ArmedTriggerIdentity Identity,
        AutomationRunParameters RunParameters,
        string? Secret);

    private async Task<WebhookTriggerTarget?> ResolveWebhookFromStoreAsync(string webhookId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var protector = scope.ServiceProvider.GetService<TriggerConfigProtector>();
        var candidates = await dbContext.AutomationTriggers
            .AsNoTracking()
            .Include(t => t.Automation)
            .Where(t => t.TriggerTypeId == WebhookTriggerTypeId && t.IsEnabled && t.Automation.IsEnabled)
            .ToListAsync(cancellationToken);

        foreach (var trigger in candidates)
        {
            var config = ParseConfig(trigger.ConfigurationJson);
            if (config.TryGetValue("webhookId", out var configuredId) &&
                string.Equals(configuredId, webhookId, StringComparison.Ordinal))
            {
                var secret = protector is null
                    ? config.GetValueOrDefault("secret")
                    : ParseConfig(protector.Unprotect(trigger.TriggerTypeId, trigger.ConfigurationJson, trigger.Id)).GetValueOrDefault("secret");
                return new WebhookTriggerTarget(
                    trigger.AutomationId,
                    trigger.Id,
                    trigger.Automation.CreatedByUserId,
                    new ArmedTriggerIdentity(trigger.TriggerTypeId, trigger.ConfigurationJson),
                    new AutomationRunParameters(
                        trigger.Automation.WorkflowId, trigger.Automation.InputParametersJson, trigger.Automation.IsDebugMode),
                    secret);
            }
        }

        return null;
    }

    private Task FireNotArmedHere(WebhookTriggerTarget target)
    {
        using var scope = scopeFactory.CreateScope();
        scope.ServiceProvider.GetRequiredService<TriggerSyncRunner>()
            .TryEnqueueFireNotArmedHere(target.AutomationId, target.TriggerId, target.Identity, target.RunParameters);
        return Task.CompletedTask;
    }

    private static Dictionary<string, string> ParseConfig(string? configurationJson)
    {
        if (string.IsNullOrWhiteSpace(configurationJson))
            return new Dictionary<string, string>();

        var parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(configurationJson);
        if (parsed == null)
            return new Dictionary<string, string>();

        var result = new Dictionary<string, string>(parsed.Count);
        foreach (var (key, value) in parsed)
        {
            result[key] = value.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                JsonValueKind.String => value.GetString() ?? string.Empty,
                _ => value.GetRawText(),
            };
        }

        return result;
    }

    public async Task<IReadOnlyList<WebhookInvocationResponse>> GetInvocationsAsync(Guid ownerUserId, string webhookId, int limit = 50, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var invocations = await dbContext.WebhookInvocations
            .Where(x => x.OwnerUserId == ownerUserId && x.WebhookId == webhookId)
            .OrderByDescending(x => x.Timestamp)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return invocations
            .Select(x => new WebhookInvocationResponse(
                x.Id,
                x.Timestamp,
                x.SourceIp,
                x.StatusCode,
                x.HeadersJson,
                x.BodyJson))
            .ToList()
            .AsReadOnly();
    }

    public async Task<bool> ReplayInvocationAsync(Guid ownerUserId, string webhookId, Guid invocationId, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var invocation = await dbContext.WebhookInvocations.FirstOrDefaultAsync(x => x.Id == invocationId && x.OwnerUserId == ownerUserId && x.WebhookId == webhookId, cancellationToken);
        if (invocation == null)
        {
            logger.LogWarning("Webhook invocation {InvocationId} not found.", invocationId);
            return false;
        }

        var headers = invocation.HeadersJson != null
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(invocation.HeadersJson)
            : null;

        return await DispatchAsync(invocation.WebhookId, secret: null, replayOwnerUserId: ownerUserId, invocation.BodyJson, headers, invocation.SourceIp, cancellationToken) is not null;
    }

    private async Task<Guid> LogInvocationAsync(Guid ownerUserId, string webhookId, IReadOnlyDictionary<string, string>? headers, string? body, string? sourceIp, int statusCode, Guid? executionLogId, CancellationToken cancellationToken)
    {
        var invocationId = Guid.NewGuid();
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var headersJson = headers != null ? JsonSerializer.Serialize(headers) : null;
            var invocation = new WebhookInvocation(
                invocationId,
                ownerUserId,
                webhookId,
                DateTimeOffset.UtcNow,
                headersJson,
                body,
                sourceIp,
                statusCode,
                executionLogId);

            dbContext.WebhookInvocations.Add(invocation);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to log webhook invocation for {WebhookId}.", LogValue.Safe(webhookId));
        }

        return invocationId;
    }

    private static bool SecretsMatch(string? expected, string? actual)
    {
        if (expected == null) return true;
        if (actual == null) return false;

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);

        var expectedHash = SHA256.HashData(expectedBytes);
        var actualHash = SHA256.HashData(actualBytes);

        return CryptographicOperations.FixedTimeEquals(expectedHash, actualHash);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook {WebhookId} accepted; dispatching workflow in the background.")]
    private static partial void LogWebhookAccepted(ILogger logger, string? webhookId);
}
