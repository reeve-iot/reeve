using System.Collections.Concurrent;
using System.Collections.Frozen;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Bootstrap;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins.Cluster;

public interface IPluginPoolAssignmentConvergence
{
    Task RunAsync(CancellationToken superseded, IReadOnlySet<string>? placed = null);

    string? RefusalOf(Guid instanceId, string assignedPoolId);
}

internal sealed partial class PluginPoolAssignmentConvergence(
    IMisplacedScopes scopes,
    IRunningPluginPools instances,
    PluginRuntimeRecords runtimeRecords,
    ISafeModeState safeMode,
    IOptions<PluginsOptions> options,
    TimeProvider timeProvider,
    ILogger<PluginPoolAssignmentConvergence> logger,
    IHostApplicationLifetime lifetime,
    IWaitingInstanceStarts starts) : IPluginPoolAssignmentConvergence
{
    private readonly SemaphoreSlim passLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, MoveRefusal> refusals = new();

    public string? RefusalOf(Guid instanceId, string assignedPoolId) =>
        refusals.TryGetValue(instanceId, out var kept) && string.Equals(kept.AssignedPoolId, assignedPoolId, StringComparison.Ordinal)
            ? kept.Reason
            : null;

    public async Task RunAsync(CancellationToken superseded, IReadOnlySet<string>? placed = null)
    {
        if (safeMode.IsActive)
        {
            LogSafeModeNothingMoved(logger);
            return;
        }

        try
        {
            using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(superseded, lifetime.ApplicationStopping);
            if (!await runtimeRecords.WaitForBootAsync(interrupted.Token).ConfigureAwait(false))
                return;

            await DeferredWorkRetry.RunAsync(_ => WalkAsync(placed ?? FrozenSet<string>.Empty, interrupted.Token), options.Value, timeProvider, interrupted.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (superseded.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> WalkAsync(IReadOnlySet<string> placed, CancellationToken interrupted)
    {
        interrupted.ThrowIfCancellationRequested();
        try
        {
            var requested = await RequestMovesAsync(interrupted).ConfigureAwait(false);
            await Task.WhenAll(requested.Select(move => ObserveAsync(move.Instance, move.Completion, interrupted))).ConfigureAwait(false);
            if (placed.Count > 0)
            {
                await starts.RecoverInstancesAsync(type => placed.Contains(PluginGrantState.Fold(type)), interrupted).ConfigureAwait(false);
            }

            var left = instances.Misplaced();
            var stillMisplaced = left.Select(instance => instance.InstanceId).ToHashSet();
            foreach (var kept in refusals.Keys.Where(id => !stillMisplaced.Contains(id)))
            {
                refusals.TryRemove(kept, out _);
                runtimeRecords.Occurrences.EndStretch(new FaultSubject.Instance(kept));
            }
            if (left.Count == 0)
                return false;

            LogInstancesStillMisplaced(
                logger,
                left.Count,
                string.Join("; ", left.Select(instance =>
                    $"instance {instance.InstanceId} of '{instance.PluginTypeId}' runs in pool '{instance.PoolId}' and is assigned to pool '{instance.AssignedPoolId}'")));
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogMovingInstancesFailed(logger, ex);
            return true;
        }
    }

    private async Task<List<(MisplacedInstance Instance, Task<PluginInstanceManager.LaneAnswer> Completion)>> RequestMovesAsync(
        CancellationToken interrupted)
    {
        await passLock.WaitAsync(interrupted).ConfigureAwait(false);
        try
        {
            await scopes.EndMisplacedAsync(interrupted).ConfigureAwait(false);
            List<(MisplacedInstance, Task<PluginInstanceManager.LaneAnswer>)> requested = [];
            foreach (var instance in instances.Misplaced())
            {
                instances.TryRequestReloadForPool(instance.InstanceId, instance.AssignedPoolId, out var completion);
                requested.Add((instance, completion));
            }

            return requested;
        }
        finally
        {
            passLock.Release();
        }
    }

    private async Task ObserveAsync(MisplacedInstance instance, Task<PluginInstanceManager.LaneAnswer> completion, CancellationToken interrupted)
    {
        try
        {
            var answer = await completion.WaitAsync(interrupted).ConfigureAwait(false);
            switch (answer.Result)
            {
                case CallResult.Ok ok:
                    refusals.TryRemove(instance.InstanceId, out _);
                    LogInstanceMoved(logger, instance.InstanceId, instance.PluginTypeId, instance.PoolId, instance.AssignedPoolId, ok.Version);
                    break;
                case CallResult.NotApplicable:
                case CallResult.Gone:
                case CallResult.NotStarted:
                    break;
                case CallResult.Cancelled:
                case CallResult.Refused { Kind: RefusalKind.Stopping }:
                    LogInstanceMoveCancelled(logger, instance.InstanceId, instance.PluginTypeId, instance.PoolId, instance.AssignedPoolId);
                    break;
                default:
                    Keep(instance, ReasonOf(answer.Result));
                    LogInstanceMoveEndedUnexpectedly(logger, instance.InstanceId, instance.PluginTypeId, instance.PoolId, instance.AssignedPoolId, Describe(answer.Result));
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Keep(instance, "the move failed");
            LogInstanceMoveFailed(logger, ex, instance.InstanceId, instance.PluginTypeId, instance.PoolId, instance.AssignedPoolId);
        }
    }

    private void Keep(MisplacedInstance instance, string reason) =>
        refusals[instance.InstanceId] = new MoveRefusal(instance.AssignedPoolId, reason);

    private static string ReasonOf(CallResult result) => result switch
    {
        CallResult.Failed { IsRefusal: true } refused => refused.Reason,
        CallResult.Failed => "the move failed",
        _ => $"the move ended with {ReadableName(result)}",
    };

    private static string ReadableName(CallResult result) => result switch
    {
        CallResult.Refused { Kind: RefusalKind.LeaseLost } => "a refusal, the lease was lost",
        CallResult.Refused { Kind: RefusalKind.BudgetSpent } => "a refusal, the budget was spent",
        CallResult.FailedToStop => "a failure to stop the instance",
        CallResult.Stopped => "the instance stopped",
        CallResult.SkippedSafeMode => "a skip, safe mode is active",
        _ => "an unexpected result",
    };

    private sealed record MoveRefusal(string AssignedPoolId, string Reason);

    private static string Describe(CallResult result) =>
        result is CallResult.Failed failed ? $"a failure ({failed.Reason})" : $"the result {result.GetType().Name}";

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin pool assignment convergence: safe mode is active, so nothing is moved.")]
    private static partial void LogSafeModeNothingMoved(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin pool assignment convergence: {Count} plugin instance(s) still run in another pool than the one their type is assigned to ({Instances}); trying again later.")]
    private static partial void LogInstancesStillMisplaced(ILogger logger, int count, string instances);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin pool assignment convergence: moving the plugin instances onto the pools of their types failed; trying again later.")]
    private static partial void LogMovingInstancesFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Moved plugin instance {InstanceId} of '{PluginTypeId}' from pool '{PoolId}' to pool '{AssignedPoolId}' ({Version}).")]
    private static partial void LogInstanceMoved(ILogger logger, Guid instanceId, string pluginTypeId, string poolId, string assignedPoolId, string? version);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Moving plugin instance {InstanceId} of '{PluginTypeId}' from pool '{PoolId}' to pool '{AssignedPoolId}' was cancelled.")]
    private static partial void LogInstanceMoveCancelled(ILogger logger, Guid instanceId, string pluginTypeId, string poolId, string assignedPoolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Moving plugin instance {InstanceId} of '{PluginTypeId}' from pool '{PoolId}' to pool '{AssignedPoolId}' ended with {Result}.")]
    private static partial void LogInstanceMoveEndedUnexpectedly(ILogger logger, Guid instanceId, string pluginTypeId, string poolId, string assignedPoolId, string result);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Moving plugin instance {InstanceId} of '{PluginTypeId}' from pool '{PoolId}' to pool '{AssignedPoolId}' failed.")]
    private static partial void LogInstanceMoveFailed(ILogger logger, Exception exception, Guid instanceId, string pluginTypeId, string poolId, string assignedPoolId);
}
