using Orleans.Configuration;

namespace Reeve.PluginHost.Grains.PoolCluster;

public static class SiloMembership
{
    public static void Apply(ClusterMembershipOptions options)
    {
        options.IAmAliveTablePublishTimeout = SiloMembershipTimings.TablePeriod;
        options.TableRefreshTimeout = SiloMembershipTimings.TablePeriod;
        options.EnableIndirectProbes = false;
        options.EnableConnectionLivenessCheck = false;
    }
}
