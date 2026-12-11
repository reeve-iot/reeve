using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed partial class PoolPublishRecovery(
    IPoolPublications publications,
    IWaitingInstanceStarts starts,
    IPoolAssignments assignments,
    ISafeModeState safeModeState,
    PluginRuntimeRecords runtimeRecords,
    PoolLaunches launches,
    ILogger<PoolPublishRecovery> logger) : BackgroundService
{
    [SingleNodeState("The start of the waiting instances for each pool replica this process observed. A peer replica starts the instances it holds when it observes its own publication, and a restarted process has none under way.")]
    private readonly ConcurrentDictionary<Task, byte> recoveries = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (safeModeState.IsActive)
        {
            return;
        }

        try
        {
            using var observation = publications.Observe(replica =>
            {
                if (launches.Connects(replica.PoolId) || runtimeRecords.IsBootFinished)
                {
                    Track(Task.Run(() => StartWaitingAsync(replica, stoppingToken), CancellationToken.None));
                }
            });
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

    private void Track(Task recovery)
    {
        recoveries[recovery] = 0;
        _ = recovery.ContinueWith(
            finished => recoveries.TryRemove(finished, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task StartWaitingAsync(PoolReplica replica, CancellationToken stoppingToken)
    {
        try
        {
            var requested = await starts.RecoverInstancesAsync(
                type => !replica.Lost.IsCancellationRequested
                    && string.Equals(assignments.PoolOf(type), replica.PoolId, StringComparison.Ordinal),
                stoppingToken).ConfigureAwait(false);
            if (requested > 0)
            {
                LogStarting(logger, replica.PoolId, requested);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            LogFailed(logger, exception, replica.PoolId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId} is published; starting its {Count} waiting plugin instances.")]
    private static partial void LogStarting(ILogger logger, string poolId, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Starting the plugin instances that waited for pool {PoolId} failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception, string poolId);
}
