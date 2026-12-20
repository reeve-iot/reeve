using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public readonly record struct PoolScope(string PoolId)
{
    public string ServiceId => PoolClusterIds.ClusterIdOf(PoolId);

    public string ClusterId => ServiceId;
}
