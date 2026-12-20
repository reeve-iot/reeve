using Reeve.PluginHost.Envelope;

namespace Reeve.PluginHost.Metrics;

internal readonly record struct MetricsHomeId(string ReplicaId, string Incarnation);

internal sealed record MetricsHomeView(MetricsHomeId Home, IReadOnlyDictionary<string, string> Live);

internal sealed class MetricsHome(IHostObservers observers)
{
    private MetricsHomeId? current;

    public async Task<MetricsHomeView?> ResolveAsync(CancellationToken cancellationToken)
    {
        var live = await observers.IncarnationsAsync(cancellationToken).ConfigureAwait(false);
        if (live is null)
        {
            return null;
        }

        if (current is { } held && live.TryGetValue(held.ReplicaId, out var incarnation) && incarnation == held.Incarnation)
        {
            return new MetricsHomeView(held, live);
        }

        current = live.Count == 0
            ? null
            : live.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new MetricsHomeId(pair.Key, pair.Value)).First();
        return current is { } chosen ? new MetricsHomeView(chosen, live) : null;
    }
}
