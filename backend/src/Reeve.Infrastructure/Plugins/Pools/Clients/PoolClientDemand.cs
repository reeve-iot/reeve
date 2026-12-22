using Reeve.Cluster;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public static class PoolClientDemand
{
    public static bool Serves(ReplicaPhase phase) => phase == ReplicaPhase.Serving;

    public static IReadOnlyDictionary<string, string> Of(ReplicaPhase phase, IReadOnlyDictionary<string, string> tokenHashes) =>
        Serves(phase)
            ? tokenHashes.ToDictionary(pair => pair.Key, pair => PoolTokenFingerprint.OfHash(pair.Value), StringComparer.Ordinal)
            : new Dictionary<string, string>();
}
