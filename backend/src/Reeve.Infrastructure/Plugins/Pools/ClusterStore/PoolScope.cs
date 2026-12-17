namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public readonly record struct PoolScope(string PoolId)
{
    private const string Prefix = "pool:";

    public string ServiceId => Prefix + PoolId;

    public string ClusterId => ServiceId;
}
