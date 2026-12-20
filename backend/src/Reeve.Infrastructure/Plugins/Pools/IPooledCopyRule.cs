namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPooledCopyRule
{
    bool SingleCopyFor(string pluginTypeId);
}

public sealed class PooledCopyRule(Reeve.Infrastructure.Cluster.IOwnershipCoordinationMode coordination, IPoolAssignments assignments) : IPooledCopyRule
{
    public bool SingleCopyFor(string pluginTypeId) => coordination.IsClustered && assignments.PoolOf(pluginTypeId) is not null;
}
