using Reeve.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public static class PoolClientDemand
{
    public static bool Serves(ReplicaPhase phase, bool safeMode) => phase == ReplicaPhase.Serving && !safeMode;

    public static IReadOnlyDictionary<string, string> Of(ReplicaPhase phase, bool safeMode, IReadOnlyDictionary<string, string> tokenHashes) =>
        Serves(phase, safeMode)
            ? tokenHashes.ToDictionary(pair => pair.Key, pair => PoolTokenFingerprint.OfHash(pair.Value), StringComparer.Ordinal)
            : new Dictionary<string, string>();
}
