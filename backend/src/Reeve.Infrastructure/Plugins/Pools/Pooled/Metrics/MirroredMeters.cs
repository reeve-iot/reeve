using System.Diagnostics.Metrics;
using System.Text.Json;
using Reeve.Application.Telemetry;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Metrics;

internal sealed class MirroredMeters(string process) : IDisposable
{
    private const double MaxExactInteger = MetricsWireLimits.MaxExactInteger;

    private readonly KeyValuePair<string, object?> processTag = new(MetricsWireLimits.ReservedTagKey, process);

    private readonly Lock gate = new();
    [SingleNodeState("The meters this process mirrors for its own pool replica, keyed by the id the pool gave each meter. A peer replica mirrors the meters of its own pool, and a restarted process starts with none and receives its pool's declarations again.")]
    private readonly Dictionary<int, MirroredMeter> meters = [];
    [SingleNodeState("The instruments of the mirrored meters of this process, keyed by the id the pool gave each instrument. A peer replica mirrors the instruments of its own pool, and a restarted process starts with none and receives its pool's declarations again.")]
    private readonly Dictionary<int, MirroredInstrument> instruments = [];
    private bool disposed;

    public int MeterCount
    {
        get
        {
            lock (gate)
            {
                return meters.Count;
            }
        }
    }

    public int InstrumentCount
    {
        get
        {
            lock (gate)
            {
                return instruments.Count;
            }
        }
    }

    public void Apply(MetricsReport report)
    {
        List<Meter> emptied;
        lock (gate)
        {
            if (disposed)
            {
                throw Released();
            }

            var plan = Validate(report);
            emptied = Execute(plan);
        }

        foreach (var meter in emptied)
        {
            meter.Dispose();
        }
    }

    public void Dispose()
    {
        List<Meter> held;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            held = [.. meters.Values.Select(meter => meter.Meter)];
            meters.Clear();
            instruments.Clear();
        }

        foreach (var meter in held)
        {
            meter.Dispose();
        }
    }

    public static PoolCallException Released() => new(PoolCallCodes.Busy, "The backend released the mirror of this pool process's meters before the report was applied, so the report is refused and the pool sends this report's declarations again.");

    private static PoolCallException Refused(string reason) => new(PoolCallCodes.MalformedRequest, reason);

    private static void RequirePositive(int id, string what)
    {
        if (id <= 0)
        {
            throw Refused($"A {what} identifier is not positive.");
        }
    }

    private static KeyValuePair<string, object?>[] DecodeTags(IReadOnlyList<MetricTag> tags, KeyValuePair<string, object?>? appended = null)
    {
        if (tags.Count > MetricsWireLimits.MaxTagsPerSet)
        {
            throw Refused($"A tag set holds more than {MetricsWireLimits.MaxTagsPerSet} tags.");
        }

        var decoded = new KeyValuePair<string, object?>[tags.Count + (appended is null ? 0 : 1)];
        for (var index = 0; index < tags.Count; index++)
        {
            var tag = tags[index];
            if (tag.Key.Length > MetricsWireLimits.MaxTagKeyLength)
            {
                throw Refused($"A tag key is longer than {MetricsWireLimits.MaxTagKeyLength} characters.");
            }

            if (tag.Key == MetricsWireLimits.ReservedTagKey)
            {
                throw Refused($"A tag key is the reserved name {MetricsWireLimits.ReservedTagKey}.");
            }

            decoded[index] = new KeyValuePair<string, object?>(tag.Key, DecodeTagValue(tag.Value));
        }

        if (appended is { } extra)
        {
            decoded[^1] = extra;
        }

        return decoded;
    }

    private static object? DecodeTagValue(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var text = value.GetString()!;
                if (text.Length > MetricsWireLimits.MaxTagValueLength)
                {
                    throw Refused($"A tag value is longer than {MetricsWireLimits.MaxTagValueLength} characters.");
                }

                return text;
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.Number:
                return value.TryGetInt64(out var whole) ? whole : value.TryGetUInt64(out var unsigned) ? unsigned : value.GetDouble();
            default:
                throw Refused("A tag value is not a string, a number, a boolean or null.");
        }
    }

    private static void CheckValue(double value, bool integral)
    {
        if (!double.IsFinite(value))
        {
            throw Refused("A value is not a finite number.");
        }

        if (integral && (Math.Truncate(value) != value || Math.Abs(value) > MaxExactInteger))
        {
            throw Refused("A value of an integral instrument is not a whole number within 2^53.");
        }
    }

    private static bool IsObservable(MetricInstrumentKind kind) =>
        kind is MetricInstrumentKind.ObservableCounter or MetricInstrumentKind.ObservableUpDownCounter or MetricInstrumentKind.ObservableGauge;

    private static bool SameTags(IReadOnlyList<MetricTag> left, IReadOnlyList<MetricTag> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            if (left[index].Key != right[index].Key || !SameValue(left[index].Value, right[index].Value))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameValue(JsonElement left, JsonElement right) =>
        left.ValueKind == right.ValueKind && left.GetRawText() == right.GetRawText();

    private static bool SameMeter(MetricMeter left, MetricMeter right) =>
        left.Name == right.Name && left.Version == right.Version && SameTags(left.Tags, right.Tags);

    private static bool SameInstrument(MetricInstrument left, MetricInstrument right) =>
        left.MeterId == right.MeterId
        && left.Name == right.Name
        && left.Kind == right.Kind
        && left.Integral == right.Integral
        && left.Unit == right.Unit
        && left.Description == right.Description
        && SameTags(left.Tags, right.Tags)
        && SameBoundaries(left.BucketBoundaries, right.BucketBoundaries);

    private static bool SameBoundaries(IReadOnlyList<double>? left, IReadOnlyList<double>? right) =>
        left is null || right is null ? left is null && right is null : left.SequenceEqual(right);

    private static void CheckMeter(MetricMeter meter)
    {
        if (!meter.Name.StartsWith(PluginTelemetry.MeterNamePrefix, StringComparison.Ordinal))
        {
            throw Refused($"A meter name does not start with {PluginTelemetry.MeterNamePrefix}.");
        }

        if (meter.Name.Length > MetricsWireLimits.MaxNameLength || meter.Version?.Length > MetricsWireLimits.MaxNameLength)
        {
            throw Refused($"A meter name or version is longer than {MetricsWireLimits.MaxNameLength} characters.");
        }

        DecodeTags(meter.Tags);
    }

    private static void CheckInstrument(MetricInstrument instrument)
    {
        if (!Enum.IsDefined(instrument.Kind))
        {
            throw Refused("An instrument kind is not defined.");
        }

        if (instrument.Name.Length > MetricsWireLimits.MaxNameLength)
        {
            throw Refused($"An instrument name is longer than {MetricsWireLimits.MaxNameLength} characters.");
        }

        if (instrument.Unit?.Length > MetricsWireLimits.MaxUnitLength)
        {
            throw Refused($"An instrument unit is longer than {MetricsWireLimits.MaxUnitLength} characters.");
        }

        if (instrument.Description?.Length > MetricsWireLimits.MaxDescriptionLength)
        {
            throw Refused($"An instrument description is longer than {MetricsWireLimits.MaxDescriptionLength} characters.");
        }

        if (instrument.BucketBoundaries?.Count > MetricsWireLimits.MaxBucketBoundaries)
        {
            throw Refused($"An instrument holds more than {MetricsWireLimits.MaxBucketBoundaries} bucket boundaries.");
        }

        CheckBoundaries(instrument);
        DecodeTags(instrument.Tags);
    }

    private static void CheckBoundaries(MetricInstrument instrument)
    {
        if (instrument.BucketBoundaries is not { } boundaries)
        {
            return;
        }

        for (var index = 0; index < boundaries.Count; index++)
        {
            if (!double.IsFinite(boundaries[index]))
            {
                throw Refused("A bucket boundary is not a finite number.");
            }

            if (index > 0 && boundaries[index] <= boundaries[index - 1])
            {
                throw Refused("The bucket boundaries are not strictly ascending.");
            }

            if (instrument.Integral && (Math.Truncate(boundaries[index]) != boundaries[index] || Math.Abs(boundaries[index]) > MaxExactInteger))
            {
                throw Refused("A bucket boundary of an integral instrument is not a whole number within 2^53.");
            }
        }
    }

    private ReportPlan Validate(MetricsReport report)
    {
        if (report.Dropped < 0)
        {
            throw Refused("The dropped count is negative.");
        }

        var plan = new ReportPlan();
        ValidateMeters(report, plan);
        ValidateInstruments(report, plan);
        ValidatePoints(report, plan);
        ValidateObservations(report, plan);
        ValidateCompleted(report, plan);
        CheckCapacity(plan);
        return plan;
    }

    private void ValidateMeters(MetricsReport report, ReportPlan plan)
    {
        var meterIds = new HashSet<int>();
        foreach (var meter in report.Meters)
        {
            RequirePositive(meter.MeterId, "meter");
            if (!meterIds.Add(meter.MeterId))
            {
                throw Refused("A meter is declared twice in one report.");
            }

            CheckMeter(meter);
            if (meters.TryGetValue(meter.MeterId, out var held))
            {
                if (!SameMeter(held.Wire, meter))
                {
                    throw Refused("A meter identifier is declared again with other content.");
                }

                continue;
            }

            plan.NewMeters.Add(meter);
            plan.KnownMeters.Add(meter.MeterId);
        }
    }

    private void ValidateInstruments(MetricsReport report, ReportPlan plan)
    {
        var instrumentIds = new HashSet<int>();
        foreach (var instrument in report.Instruments)
        {
            RequirePositive(instrument.InstrumentId, "instrument");
            if (!instrumentIds.Add(instrument.InstrumentId))
            {
                throw Refused("An instrument is declared twice in one report.");
            }

            if (!meters.ContainsKey(instrument.MeterId) && !plan.KnownMeters.Contains(instrument.MeterId))
            {
                throw Refused("An instrument names a meter that is not declared.");
            }

            CheckInstrument(instrument);
            if (instruments.TryGetValue(instrument.InstrumentId, out var held))
            {
                if (!SameInstrument(held.Wire, instrument))
                {
                    throw Refused("An instrument identifier is declared again with other content.");
                }

                continue;
            }

            plan.NewInstruments.Add(instrument);
            plan.Declared[instrument.InstrumentId] = instrument;
        }
    }

    private void ValidatePoints(MetricsReport report, ReportPlan plan)
    {
        foreach (var point in report.Points)
        {
            var instrument = Find(plan, point.InstrumentId);
            if (IsObservable(instrument.Kind))
            {
                throw Refused("A point names an observable instrument.");
            }

            CheckValue(point.Value, instrument.Integral);
            if (instrument.Kind == MetricInstrumentKind.Counter && point.Value < 0)
            {
                throw Refused("A counter point is negative.");
            }

            plan.Points.Add(new PlannedPoint(point.InstrumentId, DecodeTags(point.Tags, processTag), point.Value));
        }
    }

    private void ValidateObservations(MetricsReport report, ReportPlan plan)
    {
        foreach (var observation in report.Observations)
        {
            var instrument = Find(plan, observation.InstrumentId);
            if (!IsObservable(instrument.Kind))
            {
                throw Refused("An observation names a synchronous instrument.");
            }

            if (observation.Samples.Count > MetricsWireLimits.MaxSeriesPerInstrument)
            {
                throw Refused($"An observation holds more than {MetricsWireLimits.MaxSeriesPerInstrument} samples.");
            }

            var samples = new List<PlannedPoint>(observation.Samples.Count);
            foreach (var sample in observation.Samples)
            {
                CheckValue(sample.Value, instrument.Integral);
                samples.Add(new PlannedPoint(observation.InstrumentId, DecodeTags(sample.Tags, processTag), sample.Value));
            }

            plan.Observations.Add(new PlannedObservation(observation.InstrumentId, samples));
        }
    }

    private void ValidateCompleted(MetricsReport report, ReportPlan plan)
    {
        foreach (var id in report.Completed)
        {
            RequirePositive(id, "instrument");
            if (instruments.ContainsKey(id) || plan.Declared.ContainsKey(id))
            {
                plan.Completed.Add(id);
            }
        }
    }

    private MetricInstrument Find(ReportPlan plan, int id)
    {
        if (instruments.TryGetValue(id, out var held))
        {
            return held.Wire;
        }

        return plan.Declared.TryGetValue(id, out var declared) ? declared : throw Refused("A measurement names an instrument that is unknown or completed.");
    }

    private void CheckCapacity(ReportPlan plan)
    {
        var completedPerMeter = new Dictionary<int, int>();
        foreach (var id in plan.Completed)
        {
            var meterId = Find(plan, id).MeterId;
            completedPerMeter[meterId] = completedPerMeter.GetValueOrDefault(meterId) + 1;
        }

        var declaredPerMeter = new Dictionary<int, int>();
        foreach (var instrument in plan.NewInstruments)
        {
            declaredPerMeter[instrument.MeterId] = declaredPerMeter.GetValueOrDefault(instrument.MeterId) + 1;
        }

        var emptiedMeters = completedPerMeter.Count(entry =>
            (meters.TryGetValue(entry.Key, out var held) ? held.InstrumentCount : 0) + declaredPerMeter.GetValueOrDefault(entry.Key) - entry.Value == 0);
        if (meters.Count + plan.NewMeters.Count - emptiedMeters > MetricsWireLimits.MaxMeters)
        {
            throw Refused($"The replica would hold more than {MetricsWireLimits.MaxMeters} meters.");
        }

        if (instruments.Count + plan.NewInstruments.Count - plan.Completed.Count > MetricsWireLimits.MaxInstruments)
        {
            throw Refused($"The replica would hold more than {MetricsWireLimits.MaxInstruments} instruments.");
        }
    }

    private List<Meter> Execute(ReportPlan plan)
    {
        foreach (var wire in plan.NewMeters)
        {
            var meter = new Meter(new MeterOptions(wire.Name) { Version = wire.Version, Tags = DecodeTags(wire.Tags, processTag), Scope = this });
            meters.Add(wire.MeterId, new MirroredMeter(wire, meter));
        }

        foreach (var wire in plan.NewInstruments)
        {
            var owner = meters[wire.MeterId];
            instruments.Add(wire.InstrumentId, MirroredInstrument.Create(owner.Meter, wire, DecodeTags(wire.Tags)));
            owner.InstrumentCount++;
        }

        foreach (var point in plan.Points)
        {
            instruments[point.InstrumentId].Record(point.Value, point.Tags);
        }

        foreach (var observation in plan.Observations)
        {
            instruments[observation.InstrumentId].Observe(observation.Samples);
        }

        var emptied = new List<Meter>();
        foreach (var id in plan.Completed)
        {
            var instrument = instruments[id];
            instruments.Remove(id);
            instrument.Complete();
            var owner = meters[instrument.Wire.MeterId];
            if (--owner.InstrumentCount == 0)
            {
                meters.Remove(instrument.Wire.MeterId);
                emptied.Add(owner.Meter);
            }
        }

        return emptied;
    }

    private sealed class MirroredMeter(MetricMeter wire, Meter meter)
    {
        public MetricMeter Wire { get; } = wire;

        public Meter Meter { get; } = meter;

        public int InstrumentCount { get; set; }
    }

    private sealed record PlannedPoint(int InstrumentId, KeyValuePair<string, object?>[] Tags, double Value);

    private sealed record PlannedObservation(int InstrumentId, List<PlannedPoint> Samples);

    private sealed class ReportPlan
    {
        public List<MetricMeter> NewMeters { get; } = [];

        public HashSet<int> KnownMeters { get; } = [];

        public List<MetricInstrument> NewInstruments { get; } = [];

        public Dictionary<int, MetricInstrument> Declared { get; } = [];

        public List<PlannedPoint> Points { get; } = [];

        public List<PlannedObservation> Observations { get; } = [];

        public HashSet<int> Completed { get; } = [];
    }

    private abstract class MirroredInstrument(MetricInstrument wire)
    {
        public MetricInstrument Wire { get; } = wire;

        public static MirroredInstrument Create(Meter meter, MetricInstrument wire, KeyValuePair<string, object?>[] tags) =>
            wire.Integral
                ? new Mirror<long>(meter, wire, tags, value => (long)value)
                : new Mirror<double>(meter, wire, tags, value => value);

        public abstract void Record(double value, KeyValuePair<string, object?>[] tags);

        public abstract void Observe(List<PlannedPoint> samples);

        public abstract void Complete();
    }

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

        public override void Observe(List<PlannedPoint> samples) =>
            observed = [.. samples.Select(sample => new Measurement<T>(convert(sample.Value), sample.Tags))];

        public override void Complete() => observed = [];

        private InstrumentAdvice<T>? Advice(MetricInstrument wire) =>
            wire.BucketBoundaries is { } boundaries
                ? new InstrumentAdvice<T> { HistogramBucketBoundaries = [.. boundaries.Select(convert)] }
                : null;

        private IEnumerable<Measurement<T>> Observed() => observed;
    }
}
