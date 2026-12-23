using System.Diagnostics.Metrics;
using System.Text.Json;
using Reeve.PluginNative;

namespace NativePluginTwin;

public sealed partial class TwinPlugin
{
    private readonly List<Meter> meters = [];

    private Task MeasureAsync(MetricsReportRequest report)
    {
        var measure = new List<Action>();
        foreach (var wire in report.Meters)
        {
            var meter = new Meter(wire.Name, wire.Version, Tags(wire.Tags));
            meters.Add(meter);
            measure.AddRange(wire.Instruments.Select(instrument => instrument.Integral
                ? Create(meter, instrument, value => (long)value)
                : Create(meter, instrument, value => value)));
        }

        measure.ForEach(record => record());
        return Task.CompletedTask;
    }

    private static Action Create<T>(Meter meter, MetricInstrument wire, Func<double, T> convert)
        where T : struct
    {
        var points = wire.Points.Select(point => (Value: convert(point.Value), Tags: Tags(point.Tags))).ToList();
        var seen = points.Select(point => new Measurement<T>(point.Value, point.Tags)).ToList();
        var tags = Tags(wire.Tags);
        switch (wire.Kind)
        {
            case MetricInstrumentKind.Counter:
                var counter = meter.CreateCounter<T>(wire.Name, wire.Unit, wire.Description, tags);
                return () => points.ForEach(point => counter.Add(point.Value, point.Tags));
            case MetricInstrumentKind.UpDownCounter:
                var level = meter.CreateUpDownCounter<T>(wire.Name, wire.Unit, wire.Description, tags);
                return () => points.ForEach(point => level.Add(point.Value, point.Tags));
            case MetricInstrumentKind.Histogram:
                var advice = new InstrumentAdvice<T> { HistogramBucketBoundaries = [.. wire.BucketBoundaries!.Select(convert)] };
                var histogram = meter.CreateHistogram(wire.Name, wire.Unit, wire.Description, tags, advice);
                return () => points.ForEach(point => histogram.Record(point.Value, point.Tags));
            case MetricInstrumentKind.Gauge:
                var gauge = meter.CreateGauge<T>(wire.Name, wire.Unit, wire.Description, tags);
                return () => points.ForEach(point => gauge.Record(point.Value, point.Tags));
            case MetricInstrumentKind.ObservableCounter:
                meter.CreateObservableCounter(wire.Name, () => seen, wire.Unit, wire.Description, tags);
                return () => { };
            case MetricInstrumentKind.ObservableUpDownCounter:
                meter.CreateObservableUpDownCounter(wire.Name, () => seen, wire.Unit, wire.Description, tags);
                return () => { };
            default:
                meter.CreateObservableGauge(wire.Name, () => seen, wire.Unit, wire.Description, tags);
                return () => { };
        }
    }

    private static KeyValuePair<string, object?>[] Tags(IReadOnlyDictionary<string, JsonElement>? tags) =>
        [.. (tags ?? new Dictionary<string, JsonElement>()).Select(tag => KeyValuePair.Create(tag.Key, ValueOf(tag.Value)))];

    private static object? ValueOf(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetInt64(),
        _ => value.GetBoolean(),
    };
}
