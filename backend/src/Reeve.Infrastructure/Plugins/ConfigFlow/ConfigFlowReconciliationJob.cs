using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Plugins.ConfigFlow;

public sealed partial class ConfigFlowReconciliationJob(
    IConfigFlowStore store,
    IConnectionMultiplexer redis,
    IOptions<ConfigFlowOptions> options,
    IServiceScopeFactory scopeFactory,
    TimeProvider time,
    ILogger<ConfigFlowReconciliationJob> logger) : IOwnedJob
{
    public const string Key = "config-flow-reconciliation";

    private readonly ConfigFlowOptions opts = options.Value;
    internal Func<CancellationToken, Task>? ReconcileForTests { get; set; }

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        LogConfigFlowReconciliationJobStartedIntervalS(logger, opts.ReconciliationIntervalSeconds);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(opts.ReconciliationIntervalSeconds), time, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await (ReconcileForTests?.Invoke(stop) ?? ReconcileAsync(stop)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "ConfigFlow reconciliation pass failed. Will retry next interval.");
            }
        }

        logger.LogInformation("ConfigFlowReconciliationJob stopped.");
    }

    internal async Task ReconcileAsync(CancellationToken ct)
    {
        var expired = await SweepDeadlinesAsync(ct);
        var corrected = await ReconcileSlotsAsync(ct);
        if (corrected > 0 || expired > 0)
        {
            LogConfigFlowReconciliationCompleteCorrectedSlot(logger, corrected, expired);
        }
        else
        {
            logger.LogDebug("ConfigFlow reconciliation complete. All slots correct; no expirations detected.");
        }
    }

    private async Task<int> SweepDeadlinesAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var due = await store.GetFlowsPastDeadlineAsync(now, opts.SweepBatchSize, ct);
        var ended = 0;
        foreach (var flowId in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await EndExpiredFlowAsync(flowId, now, ct)) ended++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to end the expired config flow {FlowId}; retrying next pass.", flowId);
            }
        }

        return ended;
    }

    private async Task<bool> EndExpiredFlowAsync(string flowId, DateTimeOffset now, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<IConfigFlowOrchestrator>();
        if (await orchestrator.EndExpiredAsync(flowId, now, ct) is not { } target) return false;

        try
        {
            var auditWriter = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
            await auditWriter.WriteAsync(
                ConfigFlowAudit.End(target.UserId, "expired", target.IsActionFlow, target.ActionInstanceId,
                    target.IsActionFlow
                        ? (object)new { flowId = target.FlowId, pluginTypeId = target.PluginTypeId, actionId = target.ActionId }
                        : new { flowId = target.FlowId }),
                ct);
            LogConfigFlowReconciliationEmittedExpiredAudit(logger, target.FlowId, target.UserId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to emit the expired audit entry for flow {FlowId} user {UserId}.", target.FlowId, target.UserId);
        }

        return true;
    }

    private async Task<int> ReconcileSlotsAsync(CancellationToken ct)
    {
        const string pattern = "configflow:user:*";
        var server = GetServer();
        if (server is null)
        {
            logger.LogWarning("Cannot reconcile config flow slots: no Redis server is available.");
            return 0;
        }

        var userIds = new HashSet<Guid>();
        await foreach (var key in server.KeysAsync(pattern: pattern, pageSize: 200).WithCancellation(ct))
        {
            var parts = key.ToString().Split(':');
            if (parts.Length >= 4 && Guid.TryParseExact(parts[2], "N", out var userId)) userIds.Add(userId);
        }

        LogConfigFlowReconciliationCheckingUsers(logger, userIds.Count);

        var corrected = 0;
        foreach (var userId in userIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var activeFlows = await store.GetActiveFlowIdsForUserAsync(userId, ct);
                corrected += await store.ReconcileUserFlowSlotsAsync(userId, activeFlows, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to reconcile config flow state for user {UserId}.", userId);
            }
        }

        return corrected;
    }

    private IServer? GetServer()
    {
        try
        {
            var endpoints = redis.GetEndPoints();
            if (endpoints.Length == 0) return null;
            return redis.GetServer(endpoints[0]);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to get Redis server endpoint for reconciliation.");
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "ConfigFlowReconciliationJob started. Interval: {Interval}s.")]
    private static partial void LogConfigFlowReconciliationJobStartedIntervalS(ILogger logger, int interval);

    [LoggerMessage(Level = LogLevel.Information, Message = "ConfigFlow reconciliation complete. Corrected {Corrected} slot(s); ended {Expired} expired flow(s).")]
    private static partial void LogConfigFlowReconciliationCompleteCorrectedSlot(ILogger logger, int corrected, int expired);

    [LoggerMessage(Level = LogLevel.Information, Message = "ConfigFlow reconciliation: emitted the expired audit entry for flow {FlowId} user {UserId}.")]
    private static partial void LogConfigFlowReconciliationEmittedExpiredAudit(ILogger logger, string flowId, Guid userId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "ConfigFlow reconciliation: checking {Count} users.")]
    private static partial void LogConfigFlowReconciliationCheckingUsers(ILogger logger, int count);
}
