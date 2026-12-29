namespace Reeve.PluginHost.Grains.PoolCluster;

public static class SiloMembershipTimings
{
    public static readonly TimeSpan TablePeriod = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan PoolTablePeriod = TimeSpan.FromSeconds(15);
}
