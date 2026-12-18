using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed partial class PoolSessionLossCleanup(
    IPoolPublications publications,
    PooledBindings bindings,
    IExternalPoolSessions sessions,
    ILogger<PoolSessionLossCleanup> logger) : BackgroundService
{
    [SingleNodeState("The wait for the loss of each pool session this process observed. A peer replica ends the bindings of the sessions it observed, and a restarted process has none under way.")]
    private readonly ConcurrentDictionary<Task, byte> waits = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var observation = publications.Observe(replica => Track(UnbindOnLossAsync(replica, stoppingToken)));
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await Task.WhenAll(waits.Keys).ConfigureAwait(false);
        }
    }

    private void Track(Task wait)
    {
        waits[wait] = 0;
        _ = wait.ContinueWith(
            finished => waits.TryRemove(finished, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task UnbindOnLossAsync(PoolReplica replica, CancellationToken stoppingToken)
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

        var ended = bindings.UnbindReplica(replica.ReplicaId);
        if (sessions.TryTakeCloseReason(replica.ReplicaId, out var closedFor))
        {
            LogClosed(logger, replica.PoolId, closedFor, ended.Count);
        }
        else
        {
            LogLost(logger, replica.PoolId, ended.Count);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The session of pool {PoolId} was lost; the bindings it held ended ({Instances} of them for instances).")]
    private static partial void LogLost(ILogger logger, string poolId, int instances);

    [LoggerMessage(Level = LogLevel.Information, Message = "The session of pool {PoolId} was closed ({Reason}); the bindings it held ended ({Instances} of them for instances).")]
    private static partial void LogClosed(ILogger logger, string poolId, string reason, int instances);
}
