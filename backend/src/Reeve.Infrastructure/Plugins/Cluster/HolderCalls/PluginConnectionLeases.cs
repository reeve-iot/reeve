using System.Collections.Concurrent;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Plugins.Cluster.HolderCalls;

internal sealed class PluginConnectionLeases
{
    private readonly ConcurrentDictionary<string, IClusterMutex> held = new(StringComparer.Ordinal);

    public void Track(string leaseKey, IClusterMutex mutex)
    {
        held[leaseKey] = mutex;
        mutex.Lost.Register(() => Untrack(leaseKey, mutex));
    }

    public void Untrack(string leaseKey, IClusterMutex mutex) =>
        held.TryRemove(new KeyValuePair<string, IClusterMutex>(leaseKey, mutex));

    public async Task<bool> HoldsAsync(string leaseKey, CancellationToken cancellationToken) =>
        held.TryGetValue(leaseKey, out var mutex)
        && !mutex.Lost.IsCancellationRequested
        && await mutex.IsValidAsync(cancellationToken).ConfigureAwait(false);
}
