using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed partial class PoolLossRecovery(
    IPoolReplicas replicas,
    PooledBindings bindings,
    IPluginInstanceManager manager,
    ILogger<PoolLossRecovery> logger) : BackgroundService
{
    public const int RestartParallelism = 4;

    [SingleNodeState("The restarts of bound instances that this process has under way after the loss of its own pool replica. A peer replica recovers the loss of its own pool, and a restarted process has none under way.")]
    private readonly ConcurrentDictionary<Task, byte> restarts = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var replica = await replicas.WaitForLocalAsync(PoolIds.Default, stoppingToken).ConfigureAwait(false);
                await WaitForLossAsync(replica, stoppingToken).ConfigureAwait(false);
                Track(RestartBoundInstancesAsync(replica, stoppingToken));
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await Task.WhenAll(restarts.Keys).ConfigureAwait(false);
        }
    }

    private static async Task WaitForLossAsync(PoolReplica replica, CancellationToken stoppingToken)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = replica.Lost.Register(() => lost.TrySetResult());
        await lost.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
    }

    private void Track(Task restart)
    {
        restarts[restart] = 0;
        _ = restart.ContinueWith(
            finished => restarts.TryRemove(finished, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task RestartBoundInstancesAsync(PoolReplica replica, CancellationToken stoppingToken)
    {
        var bound = bindings.UnbindReplica(replica.ReplicaId);
        LogLost(logger, PoolIds.Default, bound.Count);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId} was lost; restarting its {Count} plugin instances.")]
    private static partial void LogLost(ILogger logger, string poolId, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Restarting plugin instance {InstanceId} after the pool was lost failed.")]
    private static partial void LogRestartFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restarted plugin instance {InstanceId} after the pool was lost: {Result}.")]
    private static partial void LogRestarted(ILogger logger, Guid instanceId, string result);
}
