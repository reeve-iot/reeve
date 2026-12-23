using System.Diagnostics.Metrics;

namespace Reeve.PluginHost.Protocol.Plugins;

public abstract class MirroredInstrument(MetricInstrument wire)
{
    public MetricInstrument Wire { get; } = wire;

    public static MirroredInstrument Create(Meter meter, MetricInstrument wire, KeyValuePair<string, object?>[] tags) =>
        wire.Integral
            ? new Mirror<long>(meter, wire, tags, value => (long)value)
            : new Mirror<double>(meter, wire, tags, value => value);

    public abstract void Record(double value, KeyValuePair<string, object?>[] tags);

    public abstract void Observe(IEnumerable<(double Value, KeyValuePair<string, object?>[] Tags)> samples);

    public abstract void Complete();

    private sealed class Mirror<T> : MirroredInstrument
        where T : struct
    {
        private readonly Func<double, T> convert;
        private readonly Action<T, KeyValuePair<string, object?>[]>? record;
        private volatile Measurement<T>[] observed = [];

        public Mirror(Meter meter, MetricInstrument wire, KeyValuePair<string, object?>[] tags, Func<double, T> convert)
            : base(wire)
        {
            this.convert = convert;
            switch (wire.Kind)
            {
                case MetricInstrumentKind.Counter:
                    var counter = meter.CreateCounter<T>(wire.Name, wire.Unit, wire.Description, tags);
                    record = (value, measurementTags) => counter.Add(value, measurementTags);
                    break;
                case MetricInstrumentKind.UpDownCounter:
                    var upDown = meter.CreateUpDownCounter<T>(wire.Name, wire.Unit, wire.Description, tags);
                    record = (value, measurementTags) => upDown.Add(value, measurementTags);
                    break;
                case MetricInstrumentKind.Histogram:
                    var histogram = meter.CreateHistogram<T>(wire.Name, wire.Unit, wire.Description, tags, Advice(wire));
                    record = (value, measurementTags) => histogram.Record(value, measurementTags);
                    break;
                case MetricInstrumentKind.Gauge:
                    var gauge = meter.CreateGauge<T>(wire.Name, wire.Unit, wire.Description, tags);
                    record = (value, measurementTags) => gauge.Record(value, measurementTags);
                    break;
                case MetricInstrumentKind.ObservableCounter:
                    meter.CreateObservableCounter(wire.Name, Observed, wire.Unit, wire.Description, tags);
                    break;
                case MetricInstrumentKind.ObservableUpDownCounter:
                    meter.CreateObservableUpDownCounter(wire.Name, Observed, wire.Unit, wire.Description, tags);
                    break;
                default:
                    meter.CreateObservableGauge(wire.Name, Observed, wire.Unit, wire.Description, tags);
                    break;
            }
        }

        public override void Record(double value, KeyValuePair<string, object?>[] tags) => record!(convert(value), tags);

        public override void Observe(IEnumerable<(double Value, KeyValuePair<string, object?>[] Tags)> samples) =>
            observed = [.. samples.Select(sample => new Measurement<T>(convert(sample.Value), sample.Tags))];

        public override void Complete() => observed = [];

        private InstrumentAdvice<T>? Advice(MetricInstrument wire) =>
            wire.BucketBoundaries is { } boundaries
                ? new InstrumentAdvice<T> { HistogramBucketBoundaries = [.. boundaries.Select(convert)] }
                : null;

        private IEnumerable<Measurement<T>> Observed() => observed;
    }
}
