using System.Collections.Concurrent;
using Reeve.Infrastructure.Cluster.Mutex;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Automations.Seams;

public sealed class ClusterWorkflowRunLockProvider(IClusterMutexProvider mutexes) : IWorkflowRunLockProvider
{
    private readonly ConcurrentDictionary<string, object> handedOut = new();

    public async Task<IWorkflowRunLock?> TryAcquireAsync(string lockKey, CancellationToken cancellationToken = default)
    {
        var entry = new object();
        if (!handedOut.TryAdd(lockKey, entry))
        {
            return null;
        }

        IClusterMutex? mutex = null;
        try
        {
            mutex = await mutexes.TryAcquireAsync(lockKey, cancellationToken).ConfigureAwait(false);
            return mutex is null ? null : new RunLock(mutex, handedOut, lockKey, entry);
        }
        finally
        {
            if (mutex is null)
            {
                Forget(handedOut, lockKey, entry);
            }
        }
    }

    private static void Forget(ConcurrentDictionary<string, object> handedOut, string key, object entry) =>
        handedOut.TryRemove(new KeyValuePair<string, object>(key, entry));

    private sealed class RunLock(IClusterMutex mutex, ConcurrentDictionary<string, object> handedOut, string key, object entry) : IWorkflowRunLock
    {
        public Task<bool> IsValidAsync(CancellationToken cancellationToken = default) => mutex.IsValidAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            try
            {
                await mutex.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                Forget(handedOut, key, entry);
            }
        }
    }
}
