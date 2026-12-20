namespace Reeve.PluginHost.Metrics;

internal readonly record struct MetricsHomeId(string ReplicaId, string Incarnation);

internal static class MetricsHome
{
    public static MetricsHomeId? Choose(IReadOnlyDictionary<string, string> live, MetricsHomeId? declaredAt)
    {
        if (declaredAt is { } held && live.TryGetValue(held.ReplicaId, out var incarnation) && incarnation == held.Incarnation)
        {
            return held;
        }

        return live.Count == 0
            ? null
            : live.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new MetricsHomeId(pair.Key, pair.Value)).First();
    }
}
