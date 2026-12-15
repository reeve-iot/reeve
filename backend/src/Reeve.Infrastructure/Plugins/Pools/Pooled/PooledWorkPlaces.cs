using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledWorkPlaces
{
    private readonly Lock gate = new();

    [SingleNodeState("The calls this process has sent or queued to one of its own pool replicas under each work owner, so a nested block can tell that the owner's places are all taken. A peer replica counts its own calls to its own pools, and a restarted process starts with none because its pools ended with it.")]
    private readonly Dictionary<(PoolReplicaId Replica, string Owner), int> taken = [];

    public Place? TryTake(PoolReplicaId replica, string owner, bool refuseWhenFull)
    {
        var key = (replica, owner);
        lock (gate)
        {
            var count = taken.GetValueOrDefault(key);
            if (refuseWhenFull && count >= PoolCallLimits.MaxOutstandingPerOwner)
            {
                return null;
            }

            taken[key] = count + 1;
        }

        return new Place(this, key);
    }

    private void Release((PoolReplicaId Replica, string Owner) key)
    {
        lock (gate)
        {
            var count = taken[key] - 1;
            if (count == 0)
            {
                taken.Remove(key);
            }
            else
            {
                taken[key] = count;
            }
        }
    }

    internal sealed class Place(PooledWorkPlaces places, (PoolReplicaId Replica, string Owner) key) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                places.Release(key);
            }
        }
    }
}

internal sealed class PooledWorkPlacesTakenException(string owner)
    : Exception($"Every one of the {PoolCallLimits.MaxOutstandingPerOwner} places of '{owner}' on this replica is taken.")
{
    public string Owner { get; } = owner;
}
