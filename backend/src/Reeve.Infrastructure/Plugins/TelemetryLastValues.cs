using System.Collections.Concurrent;

namespace Reeve.Infrastructure.Plugins;

internal readonly record struct TelemetrySeriesKey(Guid DeviceSourceId, string MetricName);

internal readonly record struct TelemetryLastValue(string Value, DateTimeOffset RecordedAtUtc);

internal sealed class TelemetryLastValues
{
    private readonly ConcurrentDictionary<Guid, SourceValues> sources = new();

    public void Observe(Guid deviceSourceId, long stateVersion)
    {
        var source = SourceOf(deviceSourceId);
        if (stateVersion != source.StateVersion + 1)
        {
            source.ByMetric.Clear();
        }

        source.StateVersion = stateVersion;
    }

    public Dictionary<TelemetrySeriesKey, TelemetryLastValue> Read(IEnumerable<TelemetrySeriesKey> series)
    {
        var known = new Dictionary<TelemetrySeriesKey, TelemetryLastValue>();
        foreach (var key in series)
        {
            if (sources.TryGetValue(key.DeviceSourceId, out var source) && source.ByMetric.TryGetValue(key.MetricName, out var value))
            {
                known[key] = value;
            }
        }

        return known;
    }

    public void Advance(IReadOnlyDictionary<TelemetrySeriesKey, TelemetryLastValue> stored)
    {
        foreach (var (series, value) in stored)
        {
            SourceOf(series.DeviceSourceId).ByMetric[series.MetricName] = value;
        }
    }

    public void Forget(IEnumerable<Guid> deviceSourceIds)
    {
        foreach (var deviceSourceId in deviceSourceIds)
        {
            sources.TryRemove(deviceSourceId, out _);
        }
    }

    private SourceValues SourceOf(Guid deviceSourceId) => sources.GetOrAdd(deviceSourceId, static _ => new SourceValues());

    private sealed class SourceValues
    {
        public long StateVersion { get; set; }

        public ConcurrentDictionary<string, TelemetryLastValue> ByMetric { get; } = new(StringComparer.Ordinal);
    }
}
