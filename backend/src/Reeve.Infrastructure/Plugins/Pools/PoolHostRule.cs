using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PoolHostRule(IOwnershipCoordinationMode coordination, PoolLaunches launches, IPoolReplicas replicas) : IPoolHostRule
{
    public bool Holds(string poolId) =>
        coordination.IsClustered && launches.Connects(poolId) && replicas.TryGetLocal(poolId) is null;
}
