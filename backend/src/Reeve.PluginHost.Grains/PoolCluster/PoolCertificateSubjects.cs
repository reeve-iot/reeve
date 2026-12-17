namespace Reeve.PluginHost.Grains.PoolCluster;

public static class PoolCertificateSubjects
{
    public const string Backend = "backend";

    private const string PoolPrefix = "pool:";

    public static string ForPool(string poolId) => PoolPrefix + poolId;
}
