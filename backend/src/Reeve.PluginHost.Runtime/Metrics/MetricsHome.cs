using Reeve.PluginHost.Envelope;

namespace Reeve.PluginHost.Metrics;

internal readonly record struct MetricsHomeId(string ReplicaId, string Incarnation);

internal static class MetricsHome
{
    public static MetricsHomeId? Choose(IReadOnlyList<HostReplica> live, MetricsHomeId? declaredAt)
    {
        var homes = live.Select(replica => new MetricsHomeId(replica.ReplicaId, replica.Incarnation)).ToList();
        if (declaredAt is { } held && homes.Contains(held))
        {
            return held;
        }

        return homes.Count == 0 ? null : homes.MinBy(home => home.ReplicaId, StringComparer.Ordinal);
    }
}
