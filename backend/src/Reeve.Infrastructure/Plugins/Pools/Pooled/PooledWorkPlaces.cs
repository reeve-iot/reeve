using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledWorkPlaces
{
    private readonly Lock gate = new();

    [SingleNodeState("The calls this process has sent or queued to one of its own pool replicas under each work owner and each work, so a nested block can tell that the places it would wait for are all taken. A peer replica counts its own calls to its own pools, and a restarted process starts with none because its pools ended with it.")]
    private readonly Dictionary<(PoolReplicaId Replica, string Key), int> taken = [];

    public Place? TryTake(PoolReplicaId replica, string owner, string work, bool refuseWhenFull)
    {
        var ownerKey = (replica, owner);
        var workKey = (replica, WorkKey(work));
        lock (gate)
        {
            var ownerCount = taken.GetValueOrDefault(ownerKey);
            var workCount = taken.GetValueOrDefault(workKey);
            if (refuseWhenFull && (ownerCount >= PoolCallLimits.MaxOutstandingPerOwner || workCount >= PoolCallLimits.MaxOutstandingPerWork))
            {
                return null;
            }

            taken[ownerKey] = ownerCount + 1;
            taken[workKey] = workCount + 1;
        }

        return new Place(this, ownerKey, workKey);
    }

    private static string WorkKey(string work) => "work:" + work;

    private void Release((PoolReplicaId Replica, string Key) key)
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

    private void Release((PoolReplicaId Replica, string Key) ownerKey, (PoolReplicaId Replica, string Key) workKey)
    {
        lock (gate)
        {
            Release(ownerKey);
            Release(workKey);
        }
    }

    internal sealed class Place(PooledWorkPlaces places, (PoolReplicaId Replica, string Key) ownerKey, (PoolReplicaId Replica, string Key) workKey) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                places.Release(ownerKey, workKey);
            }
        }
    }
}

internal sealed class PooledWorkPlacesTakenException(string owner)
    : Exception($"Every one of the {PoolCallLimits.MaxOutstandingPerOwner} places of '{owner}', or of the {PoolCallLimits.MaxOutstandingPerWork} places its work shares with other types, on this replica is taken.")
{
    public string Owner { get; } = owner;
}
