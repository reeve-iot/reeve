using Orleans.Configuration;

namespace Reeve.PluginHost.Grains.PoolCluster;

public static class SiloMembership
{
    public static void Apply(ClusterMembershipOptions options, TimeSpan tablePeriod)
    {
        options.IAmAliveTablePublishTimeout = tablePeriod;
        options.TableRefreshTimeout = tablePeriod;
        options.EnableIndirectProbes = false;
        options.EnableConnectionLivenessCheck = false;
    }
}
