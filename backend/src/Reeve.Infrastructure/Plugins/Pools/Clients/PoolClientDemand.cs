using Reeve.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public static class PoolClientDemand
{
    public static IReadOnlyDictionary<string, string> Of(ReplicaPhase phase, bool safeMode, IReadOnlyDictionary<string, string> tokenHashes) =>
        phase == ReplicaPhase.Serving && !safeMode
            ? tokenHashes.ToDictionary(pair => pair.Key, pair => PoolTokenFingerprint.OfHash(pair.Value), StringComparer.Ordinal)
            : new Dictionary<string, string>();
}
