using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed partial class PoolLossRecovery(
    IPoolReplicas replicas,
    PooledInstances instances,
    IPluginInstanceManager manager,
    ILogger<PoolLossRecovery> logger) : BackgroundService
{
    public const int RestartParallelism = 4;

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
        var bound = instances.BoundTo(replica.ReplicaId);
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
            LogRestarted(logger, instanceId, result.GetType().Name);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogRestartFailed(logger, exception, instanceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pool {PoolId} was lost; restarting its {Count} plugin instances.")]
    private static partial void LogLost(ILogger logger, string poolId, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Restarting plugin instance {InstanceId} after the pool was lost failed.")]
    private static partial void LogRestartFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restarted plugin instance {InstanceId} after the pool was lost: {Result}.")]
    private static partial void LogRestarted(ILogger logger, Guid instanceId, string result);
}
