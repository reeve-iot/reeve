namespace Reeve.PluginHost.Grains.PoolCluster;

public static class PoolClusterIds
{
    private const string Prefix = "pool:";

    public static string ClusterIdOf(string poolId) => Prefix + poolId;
}
