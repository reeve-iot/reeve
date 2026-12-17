namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public readonly record struct PoolScope(string PoolId)
{
    private const string ServicePrefix = "pool:";

    public string ClusterId => PoolId;

    public string ServiceId => ServicePrefix + PoolId;
}
