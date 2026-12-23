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
                Check(report);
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

    private static void Check(MetricsReport report)
    {
        var meterIds = new HashSet<int>();
        foreach (var meter in report.Meters)
        {
            Require(meterIds.Add(meter.MeterId), $"The meter {meter.MeterId} is declared twice.");
            RequireLength(meter.Name, MetricsWireLimits.MaxNameLength, "name of a meter");
            RequireLength(meter.Version, MetricsWireLimits.MaxNameLength, "version of a meter");
            Require(meter.Name.StartsWith(MetricsWireLimits.MeterNamePrefix, StringComparison.Ordinal), $"The meter {meter.Name} is not reported: the name of a plugin's meter begins with {MetricsWireLimits.MeterNamePrefix}");
        }

        var observable = new Dictionary<int, bool>();
        foreach (var instrument in report.Instruments)
        {
            Require(meterIds.Contains(instrument.MeterId), $"The instrument {instrument.InstrumentId} names the meter {instrument.MeterId}, which the report does not declare.");
            Require(observable.TryAdd(instrument.InstrumentId, IsObservable(instrument.Kind)), $"The instrument {instrument.InstrumentId} is declared twice.");
            RequireLength(instrument.Name, MetricsWireLimits.MaxNameLength, "name of an instrument");
            RequireLength(instrument.Unit, MetricsWireLimits.MaxUnitLength, "unit of an instrument");
            RequireLength(instrument.Description, MetricsWireLimits.MaxDescriptionLength, "description of an instrument");
            RequireCount(instrument.BucketBoundaries?.Count, MetricsWireLimits.MaxBucketBoundaries, "bucket boundaries");
        }

        foreach (var point in report.Points)
        {
            Require(observable.TryGetValue(point.InstrumentId, out var observed) && !observed, $"A value is recorded for the instrument {point.InstrumentId}, which the report does not declare or which is observed.");
        }

        foreach (var observation in report.Observations)
        {
            Require(observable.GetValueOrDefault(observation.InstrumentId), $"The instrument {observation.InstrumentId} is observed, but the report does not declare it as observable.");
            RequireCount(observation.Samples.Count, MetricsWireLimits.MaxSeriesPerInstrument, "samples of one instrument");
        }
    }

    private static bool IsObservable(MetricInstrumentKind kind) =>
        kind is MetricInstrumentKind.ObservableCounter or MetricInstrumentKind.ObservableUpDownCounter or MetricInstrumentKind.ObservableGauge;

    private static void Require(bool kept, string otherwise)
    {
        if (!kept)
        {
            throw new ArgumentException(otherwise);
        }
    }

    private static void RequireLength(string? text, int limit, string what) =>
        Require(text is null || text.Length <= limit, $"The {what} is longer than {limit} characters.");

    private static void RequireCount(int? count, int limit, string what) =>
        Require(count is null || count <= limit, $"A report carries at most {limit} {what}.");

    private static KeyValuePair<string, object?>[] Tags(IReadOnlyList<MetricTag> tags)
    {
        RequireCount(tags.Count, MetricsWireLimits.MaxTagsPerSet, "tags of one value, meter or instrument");
        return [.. tags.Select(tag => new KeyValuePair<string, object?>(KeyOf(tag), TagValue(tag)))];
    }

    private static string KeyOf(MetricTag tag)
    {
        RequireLength(tag.Key, MetricsWireLimits.MaxTagKeyLength, "key of a tag");
        Require(tag.Key != MetricsWireLimits.ReservedTagKey, $"The tag {tag.Key} is set by the host.");
        return tag.Key;
    }

    private static string TextOf(MetricTag tag)
    {
        var text = tag.Value.GetString()!;
        RequireLength(text, MetricsWireLimits.MaxTagValueLength, "value of a tag");
        return text;
    }

    private static object? TagValue(MetricTag tag) => tag.Value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => TextOf(tag),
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
