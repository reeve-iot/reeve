namespace Reeve.PluginHost.Grains.PoolCluster;

public static class PoolCertificateSubjects
{
    public const string Backend = "backend";

    public const string BackendSilo = "backend-silo";

    public static string ForPool(string poolId) => PoolClusterIds.ClusterIdOf(poolId);
}
