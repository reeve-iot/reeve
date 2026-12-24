using System.Collections.Concurrent;
using Reeve.Infrastructure.Cluster.Mutex;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Automations.Seams;

public sealed class ClusterWorkflowLeaderGate(IClusterMutexProvider mutexes) : IWorkflowLeaderGate
{
    private readonly ConcurrentDictionary<string, byte> running = new();

    public async Task RunUnderLeaderAsync(string key, Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        if (!running.TryAdd(key, 0))
            return;

        try
        {
            await using var mutex = await mutexes.TryAcquireAsync(key, cancellationToken).ConfigureAwait(false);
            if (mutex is not null)
                await RunWhileHeldAsync(mutex, work, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            running.TryRemove(key, out _);
        }
    }

    private static async Task RunWhileHeldAsync(IClusterMutex mutex, Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        using var held = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, mutex.Lost);
        try
        {
            await work(held.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException stopped) when (mutex.Lost.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new WorkflowSweepLeadershipLostException(mutex.Key, stopped);
        }
    }
}

public sealed class WorkflowSweepLeadershipLostException(string key, Exception inner)
    : Exception($"The sweep '{key}' stopped before it finished, because this replica lost the cluster mutex that let it run. The next sweep goes on.", inner);
