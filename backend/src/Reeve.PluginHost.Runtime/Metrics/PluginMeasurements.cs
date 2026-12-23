using System.Diagnostics.Metrics;
using System.Text.Json;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Metrics;

internal sealed class PluginMeasurements : IDisposable
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, Meter> meters = [];
    private readonly Dictionary<(Meter Meter, string Declaration), MirroredInstrument> instruments = [];
    private bool disposed;

    public void Record(MetricsReport report)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            try
            {
                var points = report.Points.Select(point => (point.InstrumentId, Value: (point.Value, Tags: Tags(point.Tags)))).ToList();
                var observations = report.Observations.Select(seen => (seen.InstrumentId, Values: seen.Samples.Select(sample => (sample.Value, Tags(sample.Tags))).ToList())).ToList();
                var declared = Declare(report);
                foreach (var (instrumentId, (value, tags)) in points)
                {
                    declared[instrumentId].Record(value, tags);
                }

                foreach (var (instrumentId, values) in observations)
                {
                    declared[instrumentId].Observe(values);
                }
            }
            catch (ArgumentException refused)
            {
                throw new PoolCallException(HostFaultCodes.ArgumentInvalid, refused.Message, innerException: refused);
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            foreach (var meter in meters.Values)
            {
                meter.Dispose();
            }

            meters.Clear();
            instruments.Clear();
        }
    }

    private static KeyValuePair<string, object?>[] Tags(IReadOnlyList<MetricTag> tags) =>
        [.. tags.Select(tag => new KeyValuePair<string, object?>(tag.Key, TagValue(tag)))];

    private static object? TagValue(MetricTag tag) => tag.Value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => tag.Value.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => tag.Value.TryGetInt64(out var whole) ? whole : tag.Value.GetDouble(),
        _ => throw new ArgumentException($"The tag {tag.Key} is not a string, a number, a boolean or null."),
    };

    private Dictionary<int, MirroredInstrument> Declare(MetricsReport report)
    {
        var owners = report.Meters.ToDictionary(meter => meter.MeterId, MeterOf);
        return report.Instruments.ToDictionary(instrument => instrument.InstrumentId, instrument => InstrumentOf(owners[instrument.MeterId], instrument));
    }

    private Meter MeterOf(MetricMeter wire)
    {
        if (!wire.Name.StartsWith(MetricsWireLimits.MeterNamePrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException($"The meter {wire.Name} is not reported: the name of a plugin's meter begins with {MetricsWireLimits.MeterNamePrefix}");
        }

        var declaration = JsonSerializer.Serialize(wire with { MeterId = 0 }, PoolPluginJson.Default.MetricMeter);
        if (!meters.TryGetValue(declaration, out var meter))
        {
            ThrowIfFull(meters.Count, MetricsWireLimits.MaxMeters, "meters");
            meter = new Meter(wire.Name, wire.Version, Tags(wire.Tags));
            meters.Add(declaration, meter);
        }

        return meter;
    }

    private MirroredInstrument InstrumentOf(Meter meter, MetricInstrument wire)
    {
        var key = (meter, JsonSerializer.Serialize(wire with { InstrumentId = 0, MeterId = 0 }, PoolPluginJson.Default.MetricInstrument));
        if (!instruments.TryGetValue(key, out var instrument))
        {
            ThrowIfFull(instruments.Count, MetricsWireLimits.MaxInstruments, "instruments");
            instrument = MirroredInstrument.Create(meter, wire, Tags(wire.Tags));
            instruments.Add(key, instrument);
        }

        return instrument;
    }

    private static void ThrowIfFull(int count, int limit, string what)
    {
        if (count >= limit)
        {
            throw new PoolCallException(HostFaultCodes.LimitReached, $"The plugin already reports {limit} {what}; report under the names it began with.");
        }
    }
}
