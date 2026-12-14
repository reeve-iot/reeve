using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed partial class PoolLossRecovery(
    IPoolPublications publications,
    PooledBindings bindings,
    IPluginInstanceManager manager,
    IExternalPoolSessions sessions,
    IPoolLossOutage outage,
    ILogger<PoolLossRecovery> logger) : BackgroundService
{
    public const int RestartParallelism = 4;

    [SingleNodeState("The recovery of each pool replica this process observed, waiting for the replica's loss or restarting its bound instances. A peer replica recovers the loss of the pool replicas it observed, and a restarted process has none under way.")]
    private readonly ConcurrentDictionary<Task, byte> recoveries = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var observation = publications.Observe(replica => Track(RecoverAsync(replica, stoppingToken)));
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await Task.WhenAll(recoveries.Keys).ConfigureAwait(false);
        }
    }

    private async Task RecoverAsync(PoolReplica replica, CancellationToken stoppingToken)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = replica.Lost.Register(() => lost.TrySetResult());
        try
        {
            await lost.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        await RestartBoundInstancesAsync(replica, stoppingToken).ConfigureAwait(false);
    }

    private void Track(Task recovery)
    {
        recoveries[recovery] = 0;
        _ = recovery.ContinueWith(
            finished => recoveries.TryRemove(finished, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task RestartBoundInstancesAsync(PoolReplica replica, CancellationToken stoppingToken)
    {
        var bound = bindings.UnbindReplica(replica.ReplicaId);
        if (sessions.TryTakeCloseReason(replica.ReplicaId, out var closedFor))
        {
            LogClosed(logger, replica.PoolId, closedFor, bound.Count);
        }
        else
        {
            LogLost(logger, replica.PoolId, bound.Count);
        }

        try
        {
            await Parallel.ForEachAsync(
                bound,
                new ParallelOptions { MaxDegreeOfParallelism = RestartParallelism, CancellationToken = stoppingToken },
                RestartAsync).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask RestartAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        try
        {
            var result = await manager.RestartInstanceWithResultAsync(instanceId, cancellationToken).ConfigureAwait(false);
            if (result is CallResult.Ok)
            {
                LogRestarted(logger, instanceId, result.GetType().Name);
            }
            else if (result is CallResult.Failed { AwayPoolId: not null } or CallResult.NotStarted { Reason: NotStartedReason.NotPoolHost })
            {
                if (result is CallResult.NotStarted)
                {
                    outage.NotePoolLost(instanceId);
                }

                if (logger.IsEnabled(LogLevel.Debug))
                {
                    var described = Describe(result);
                    LogRestartWaitsForPool(logger, instanceId, described);
                }
            }
            else
            {
                LogRestartNotOk(logger, instanceId, Describe(result));
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogRestartFailed(logger, exception, instanceId);
        }
    }

    private static string Describe(CallResult result) => ReasonOf(result).TrimEnd('.');

    private static string ReasonOf(CallResult result) => result switch
    {
        CallResult.Failed failed => $"{nameof(CallResult.Failed)}: {failed.Reason}",
        CallResult.FailedToStop failed => $"{nameof(CallResult.FailedToStop)}: {failed.Reason}",
        CallResult.Refused refused => $"{nameof(CallResult.Refused)}: {refused.Kind}",
        CallResult.NotStarted notStarted => $"{nameof(CallResult.NotStarted)}: {notStarted.Reason}",
        _ => result.GetType().Name,
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Restarting plugin instance {InstanceId} after the pool was lost did not succeed: {Result}.")]
    private static partial void LogRestartNotOk(ILogger logger, Guid instanceId, string result);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Restarting plugin instance {InstanceId} after the pool was lost met no pool: {Result}.")]
    private static partial void LogRestartWaitsForPool(ILogger logger, Guid instanceId, string result);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId} was lost; restarting its {Count} plugin instances.")]
    private static partial void LogLost(ILogger logger, string poolId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId} was closed ({Reason}); restarting its {Count} plugin instances.")]
    private static partial void LogClosed(ILogger logger, string poolId, string reason, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Restarting plugin instance {InstanceId} after the pool was lost failed.")]
    private static partial void LogRestartFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restarted plugin instance {InstanceId} after the pool was lost: {Result}.")]
    private static partial void LogRestarted(ILogger logger, Guid instanceId, string result);
}
