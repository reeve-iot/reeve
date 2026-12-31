using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Common;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations.Triggers;

internal sealed partial class WebhookTriggerService(
    ILogger<WebhookTriggerService> logger,
    IServiceScopeFactory scopeFactory,
    AutomationTriggerIndexes indexes,
    TriggerConfigProtector protector,
    IAutomationFires fires) : IWebhookTriggerService
{
    public async Task<Guid?> TriggerWebhookAsync(string webhookId, string? secret, string? body, IReadOnlyDictionary<string, string>? headers, string? sourceIp, CancellationToken cancellationToken = default)
    {
        var target = Loaded(webhookId);
        if (target is null || !SecretsMatch(target, secret))
        {
            target = await ReadAsync(webhookId, cancellationToken);
            if (target is null)
            {
                LogNotFound(webhookId);
                return null;
            }

            if (!SecretsMatch(target, secret))
            {
                logger.LogWarning("Webhook {WebhookId} was called from {SourceIp} with a missing or wrong secret; the call was refused and not stored.",
                    LogValue.Safe(webhookId), LogValue.Safe(sourceIp));
                return null;
            }
        }

        return await StoreAndStartAsync(
            target, webhookId, headers is null ? null : JsonSerializer.Serialize(headers), body, sourceIp, cancellationToken);
    }

    private EnabledTrigger? Loaded(string webhookId) => indexes.TryGetCurrent()?.Webhook(webhookId);

    private async Task<EnabledTrigger?> ReadAsync(string webhookId, CancellationToken cancellationToken)
    {
        try
        {
            return AutomationTriggerIndex.Build(await ReadWebhooksAsync(cancellationToken), NullLogger.Instance).Webhook(webhookId);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Webhook {WebhookId} could not be looked up; the caller was told to call again.", LogValue.Safe(webhookId));
            throw new WebhookUnavailableException(ex);
        }
    }

    private async Task<List<EnabledTrigger>> ReadWebhooksAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Automations
            .AsNoTracking()
            .Where(AutomationRun.Rule)
            .SelectMany(
                automation => automation.Triggers.Where(t => t.TriggerTypeId == BuiltInTriggerTypes.Webhook && t.IsEnabled),
                (automation, t) => new EnabledTrigger(t.Id, t.AutomationId, t.TriggerTypeId, t.ConfigurationJson, automation.CreatedByUserId))
            .ToListAsync(cancellationToken);
    }

    private void LogNotFound(string webhookId) =>
        logger.LogWarning("Webhook {WebhookId} not found or not active.", LogValue.Safe(webhookId));

    private async Task<Guid> StoreAndStartAsync(
        EnabledTrigger target, string webhookId, string? headersJson, string? body, string? sourceIp, CancellationToken cancellationToken)
    {
        var invocation = new WebhookInvocation(
            Guid.NewGuid(), target.CreatedByUserId, webhookId, DateTimeOffset.UtcNow, headersJson, body, sourceIp,
            StatusCodes.Status202Accepted, executionLogId: null);
        await StoreAsync(invocation, cancellationToken);

        try
        {
            var result = await fires.FireAsync(
                new AutomationFire(
                    target.AutomationId, target.Id, target.TriggerTypeId, target.ConfigurationJson, invocation.Timestamp,
                    Payload: null, FiringDeviceId: null, Interval: null),
                CancellationToken.None);
            LogCallHandled(logger, LogValue.Safe(webhookId), result);
            return invocation.Id;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Webhook {WebhookId} could not start its automation; the caller was told to call again.", LogValue.Safe(webhookId));
            await MarkFailedAsync(invocation.Id);
            throw new WebhookUnavailableException(ex);
        }
    }

    private async Task StoreAsync(WebhookInvocation invocation, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.WebhookInvocations.Add(invocation);
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "A call of webhook {WebhookId} could not be stored; the caller was told to call again.", LogValue.Safe(invocation.WebhookId));
            throw new WebhookUnavailableException(ex);
        }
    }

    private async Task MarkFailedAsync(Guid invocationId)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().WebhookInvocations
                .Where(invocation => invocation.Id == invocationId)
                .ExecuteUpdateAsync(
                    row => row.SetProperty(invocation => invocation.StatusCode, StatusCodes.Status503ServiceUnavailable),
                    CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Webhook invocation {InvocationId} stays marked as accepted, although its automation did not start.", invocationId);
        }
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

        var target = Loaded(webhookId) is { } loaded && loaded.CreatedByUserId == ownerUserId
            ? loaded
            : await ReadAsync(webhookId, cancellationToken);
        if (target is null || target.CreatedByUserId != ownerUserId)
        {
            LogNotFound(webhookId);
            return false;
        }

        await StoreAndStartAsync(target, webhookId, invocation.HeadersJson, invocation.BodyJson, invocation.SourceIp, cancellationToken);
        return true;
    }

    private bool SecretsMatch(EnabledTrigger trigger, string? actual)
    {
        var configuration = JsonNode.Parse(protector.Unprotect(trigger.TriggerTypeId, trigger.ConfigurationJson, trigger.Id))!.AsObject();
        if (!configuration.TryGetPropertyValue("secret", out var expected)) return true;
        if (expected is null || actual is null) return false;

        var expectedBytes = Encoding.UTF8.GetBytes(expected.ToString());
        var actualBytes = Encoding.UTF8.GetBytes(actual);

        var expectedHash = SHA256.HashData(expectedBytes);
        var actualHash = SHA256.HashData(actualBytes);

        return CryptographicOperations.FixedTimeEquals(expectedHash, actualHash);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook {WebhookId} was called; its automation: {Result}.")]
    private static partial void LogCallHandled(ILogger logger, string? webhookId, AutomationFireResult result);
}
