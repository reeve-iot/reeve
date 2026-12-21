using System.Collections.Concurrent;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PoolMembershipReadings
{
    private readonly ConcurrentDictionary<string, bool> unreadable = new(StringComparer.Ordinal);

    public bool BecameUnreadable(string poolId) => unreadable.TryAdd(poolId, true);

    public void BecameReadable(string poolId) => unreadable.TryRemove(poolId, out _);
}
