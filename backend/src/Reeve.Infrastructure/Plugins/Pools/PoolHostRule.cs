using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Plugins.Pools;

public sealed class PoolHostRule(
    IOwnershipCoordinationMode coordination, PoolLaunches launches, IPoolReplicas replicas, IPoolAssignments assignments) : IPoolHostRule
{
    public bool SingleCopy(string poolId) => coordination.IsClustered && launches.Connects(poolId);

    public bool Holds(string poolId) => SingleCopy(poolId) && replicas.TryGetLocal(poolId) is null;

    public string? PoolOf(string pluginTypeId) => assignments.PoolOf(pluginTypeId);
}
