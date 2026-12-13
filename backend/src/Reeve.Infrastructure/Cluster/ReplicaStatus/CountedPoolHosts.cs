using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Cluster.ReplicaStatus;

internal static class CountedPoolHosts
{
    public static Dictionary<string, PoolHost> Of(ReplicaRoster roster)
    {
        var hosts = new Dictionary<string, PoolHost>(StringComparer.Ordinal);
        foreach (var counted in roster.CountedHosts())
        {
            foreach (var pool in counted.Pools)
            {
                var host = new PoolHost(pool.PoolId, counted.ReplicaId, counted.Report.ProcessId, pool.PoolReplicaId, pool.SinceUtc, pool.Build, pool.Instances, pool.FeedSubscribed ?? false);
                if (!hosts.TryGetValue(pool.PoolId, out var held) || Later(host, held))
                {
                    hosts[pool.PoolId] = host;
                }
            }
        }

        return hosts;
    }

    private static bool Later(PoolHost candidate, PoolHost held) =>
        candidate.SinceUtc != held.SinceUtc
            ? candidate.SinceUtc > held.SinceUtc
            : string.CompareOrdinal(candidate.HostReplicaId, held.HostReplicaId) < 0;
}
