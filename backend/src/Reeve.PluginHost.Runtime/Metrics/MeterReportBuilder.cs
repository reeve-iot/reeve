using System.Diagnostics.Metrics;
using System.Numerics;
using System.Runtime.InteropServices;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Metrics;

internal enum MeterShape
{
    Sum,
    Last,
    Spread,
    Observed,
}

internal readonly record struct MeterAdmission(InstrumentState? State, string? Refusal);

internal sealed class MeterState(int id, Meter source, MetricMeter wire, int cost)
{
    public int Id { get; } = id;

    public Meter Source { get; } = source;

    public MetricMeter Wire { get; } = wire;

    public int Cost { get; } = cost;

    public int LiveInstruments { get; set; }
}

internal sealed class InstrumentState(int id, MeterState meter, MeterShape shape, MetricInstrument wire, int cost)
{
    public int Id { get; } = id;

    public MeterState Meter { get; } = meter;

    public MeterShape Shape { get; } = shape;

    public MetricInstrument Wire { get; } = wire;

    public int Cost { get; } = cost;

    public bool Declared { get; set; }

    public bool Offered { get; set; }

    public bool Retired { get; set; }

    public bool Closed { get; set; }

    public bool BackendHoldsSamples { get; set; }

    public Dictionary<MeterTagSet, double>? Totals { get; set; }

    public Dictionary<MeterTagSet, List<double>>? Spread { get; set; }

    public int SpreadCount { get; set; }

    public List<KeyValuePair<MeterTagSet, double>>? Samples { get; set; }
}

internal sealed class MeterReportBuilder
{
    public const int CharacterBytes = 6;
    public const int ReportOverheadBytes = 256;
    public const int RecordOverheadBytes = 256;
    public const int PointOverheadBytes = 128;
    public const int TagOverheadBytes = 64;
    public const int BoundaryBytes = 32;
    public const int CompletedIdBytes = 16;

    private readonly Lock gate = new();
    private readonly MeterTagValue[] scratch = new MeterTagValue[MetricsWireLimits.MaxTagsPerSet];
    private readonly Dictionary<Meter, MeterState> meters = [];
    private readonly List<InstrumentState> live = [];
    private readonly List<InstrumentState> completing = [];
    private int nextMeterId;
    private int nextInstrumentId;
    private long dropped;

    public MeterReportBuilder(int lastMeterId = 0, int lastInstrumentId = 0)
    {
        Incarnation = Guid.NewGuid();
        nextMeterId = lastMeterId;
        nextInstrumentId = lastInstrumentId;
    }

    public Guid Incarnation { get; }

    public long PendingDropped => Interlocked.Read(ref dropped);

    public MeterAdmission Admit(Instrument instrument)
    {
        var meter = instrument.Meter;
        if (!meter.Name.StartsWith(MetricsWireLimits.MeterNamePrefix, StringComparison.Ordinal))
        {
            return default;
        }

        if (Refuse(instrument, out var kind, out var integral, out var boundaries, out var meterTags, out var meterCost, out var instrumentTags, out var instrumentCost) is { } refusal)
        {
            return new MeterAdmission(null, refusal);
        }

        lock (gate)
        {
            if (live.Count >= MetricsWireLimits.MaxInstruments)
            {
                return new MeterAdmission(null, $"the pool already collects {MetricsWireLimits.MaxInstruments} instruments");
            }

            if (nextInstrumentId == int.MaxValue)
            {
                return new MeterAdmission(null, "the pool has used every instrument identifier");
            }

            if (!meters.TryGetValue(meter, out var meterState))
            {
                if (meters.Count >= MetricsWireLimits.MaxMeters)
                {
                    return new MeterAdmission(null, $"the pool already collects {MetricsWireLimits.MaxMeters} meters");
                }

                if (nextMeterId == int.MaxValue)
                {
                    return new MeterAdmission(null, "the pool has used every meter identifier");
                }

                var meterId = ++nextMeterId;
                meterState = new MeterState(
                    meterId,
                    meter,
                    new MetricMeter(meterId, meter.Name, meter.Version, meterTags),
                    RecordOverheadBytes + (CharacterBytes * (meter.Name.Length + (meter.Version?.Length ?? 0))) + meterCost);
                meters.Add(meter, meterState);
            }

            var instrumentId = ++nextInstrumentId;
            var wire = new MetricInstrument(instrumentId, meterState.Id, instrument.Name, kind, integral, instrument.Unit, instrument.Description, instrumentTags, boundaries);
            var cost = RecordOverheadBytes
                + (CharacterBytes * (instrument.Name.Length + (instrument.Unit?.Length ?? 0) + (instrument.Description?.Length ?? 0)))
                + instrumentCost
                + (BoundaryBytes * (boundaries?.Length ?? 0));
            var state = new InstrumentState(instrumentId, meterState, ShapeOf(kind), wire, cost);
            meterState.LiveInstruments++;
            live.Add(state);
            return new MeterAdmission(state, null);
        }
    }

    public void Record(InstrumentState state, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (!double.IsFinite(value) || (value < 0 && state.Wire.Kind == MetricInstrumentKind.Counter))
        {
            CountDropped(1);
            return;
        }

        lock (gate)
        {
            if (state.Closed)
            {
                return;
            }

            if (!MeterTagSetComparer.TryProbe(tags, scratch, out var probe))
            {
                CountDropped(1);
                return;
            }

            try
            {
                switch (state.Shape)
                {
                    case MeterShape.Sum:
                        Sum(state, value, probe);
                        break;
                    case MeterShape.Last:
                        Last(state, value, probe);
                        break;
                    case MeterShape.Spread:
                        Spread(state, value, probe);
                        break;
                    default:
                        Observe(state, value, probe);
                        break;
                }
            }
            finally
            {
                probe.Values.Clear();
            }
        }
    }

    public void Complete(InstrumentState state)
    {
        lock (gate)
        {
            if (!live.Remove(state))
            {
                return;
            }

            state.Closed = true;
            completing.Add(state);
            if (--state.Meter.LiveInstruments == 0)
            {
                meters.Remove(state.Meter.Source);
            }
        }
    }

    public IReadOnlyList<int> ResetDeclarations()
    {
        lock (gate)
        {
            var declared = new List<int>();
            foreach (var state in live.Concat(completing))
            {
                if (state.Declared)
                {
                    declared.Add(state.Id);
                }

                state.Declared = false;
                state.BackendHoldsSamples = false;
            }

            return declared;
        }
    }

    public void CountDropped(long count) => Interlocked.Add(ref dropped, count);

    public long TakeDropped() => Interlocked.Exchange(ref dropped, 0);

    public MeterFlush Take()
    {
        var detached = new List<DetachedState>();
        lock (gate)
        {
            completing.RemoveAll(state => state.Retired);
            foreach (var state in completing)
            {
                Detach(state, true, detached);
            }

            foreach (var state in live)
            {
                Detach(state, false, detached);
            }
        }

        return new MeterFlush(this, detached.Select(entry => new FlushItem(this, entry)).ToList());
    }

    private static MeterShape ShapeOf(MetricInstrumentKind kind) => kind switch
    {
        MetricInstrumentKind.Counter or MetricInstrumentKind.UpDownCounter => MeterShape.Sum,
        MetricInstrumentKind.Gauge => MeterShape.Last,
        MetricInstrumentKind.Histogram => MeterShape.Spread,
        _ => MeterShape.Observed,
    };

    private static void Detach(InstrumentState state, bool completed, List<DetachedState> into)
    {
        var detached = new DetachedState(state, completed, state.Totals, state.Spread, state.Samples);
        state.Totals = null;
        state.Spread = null;
        state.SpreadCount = 0;
        state.Samples = null;
        var hasData = detached.Totals is not null || detached.Spread is not null || detached.Samples is not null;
        var needsEmptyObservation = state.Shape == MeterShape.Observed && !completed && state.BackendHoldsSamples;
        var needsDeclaration = state.Offered && !state.Declared;
        var needsCompletion = completed && (state.Declared || state.Offered);
        if (hasData || needsEmptyObservation || needsDeclaration || needsCompletion)
        {
            into.Add(detached);
        }
        else if (completed)
        {
            state.Retired = true;
        }
    }

    private void Sum(InstrumentState state, double value, MeterTagProbe tags)
    {
        var totals = state.Totals ??= new Dictionary<MeterTagSet, double>(MeterTagSetComparer.Instance);
        var lookup = totals.GetAlternateLookup<MeterTagProbe>();
        if (lookup.TryGetValue(tags, out var current))
        {
            var sum = current + value;
            if (state.Wire.Integral && (Math.Abs(sum) > MetricsWireLimits.MaxExactInteger || sum - current != value))
            {
                CountDropped(1);
                return;
            }

            lookup[tags] = sum;
        }
        else
        {
            AddSeries(totals, lookup, value, tags);
        }
    }

    private void Last(InstrumentState state, double value, MeterTagProbe tags)
    {
        var totals = state.Totals ??= new Dictionary<MeterTagSet, double>(MeterTagSetComparer.Instance);
        var lookup = totals.GetAlternateLookup<MeterTagProbe>();
        if (lookup.ContainsKey(tags))
        {
            lookup[tags] = value;
        }
        else
        {
            AddSeries(totals, lookup, value, tags);
        }
    }

    private void AddSeries(
        Dictionary<MeterTagSet, double> totals,
        Dictionary<MeterTagSet, double>.AlternateLookup<MeterTagProbe> lookup,
        double value,
        MeterTagProbe tags)
    {
        if (totals.Count >= MetricsWireLimits.MaxSeriesPerInstrument || !tags.ResolveObjects())
        {
            CountDropped(1);
            return;
        }

        lookup[tags] = value;
    }

    private void Spread(InstrumentState state, double value, MeterTagProbe tags)
    {
        var spread = state.Spread ??= new Dictionary<MeterTagSet, List<double>>(MeterTagSetComparer.Instance);
        var lookup = spread.GetAlternateLookup<MeterTagProbe>();
        if (state.SpreadCount >= MetricsWireLimits.MaxHistogramValues)
        {
            CountDropped(1);
            return;
        }

        if (lookup.TryGetValue(tags, out var values))
        {
            values.Add(value);
            state.SpreadCount++;
            return;
        }

        if (spread.Count >= MetricsWireLimits.MaxSeriesPerInstrument || !tags.ResolveObjects())
        {
            CountDropped(1);
            return;
        }

        lookup[tags] = [value];
        state.SpreadCount++;
    }

    private void Observe(InstrumentState state, double value, MeterTagProbe tags)
    {
        var samples = state.Samples ??= [];
        if (samples.Count >= MetricsWireLimits.MaxSeriesPerInstrument || !tags.ResolveObjects())
        {
            CountDropped(1);
            return;
        }

        samples.Add(new KeyValuePair<MeterTagSet, double>(MeterTagSetComparer.Instance.Create(tags), value));
    }

    private static string? Refuse(
        Instrument instrument,
        out MetricInstrumentKind kind,
        out bool integral,
        out double[]? boundaries,
        out MetricTag[] meterTags,
        out int meterCost,
        out MetricTag[] instrumentTags,
        out int instrumentCost)
    {
        kind = default;
        integral = false;
        boundaries = null;
        meterTags = [];
        meterCost = 0;
        instrumentTags = [];
        instrumentCost = 0;
        var meter = instrument.Meter;
        if (!TryKind(instrument, out kind, out var valueType))
        {
            return "it is not one of the instrument types of System.Diagnostics.Metrics";
        }

        integral = valueType == typeof(byte) || valueType == typeof(short) || valueType == typeof(int) || valueType == typeof(long);
        var textRefusal = RefuseText(meter, instrument);
        if (textRefusal is not null)
        {
            return textRefusal;
        }

        if (!TryTags(meter.Tags, out meterTags, out meterCost, out var refusal))
        {
            return $"a meter tag breaks a limit: {refusal}";
        }

        if (!TryTags(instrument.Tags, out instrumentTags, out instrumentCost, out refusal))
        {
            return $"an instrument tag breaks a limit: {refusal}";
        }

        boundaries = Boundaries(instrument);
        return RefuseBoundaries(instrument, boundaries);
    }

    private static string? RefuseText(Meter meter, Instrument instrument)
    {
        if (meter.Name.Length > MetricsWireLimits.MaxNameLength || !MeterText.IsWellFormed(meter.Name))
        {
            return $"the meter name is not text or is longer than {MetricsWireLimits.MaxNameLength} characters";
        }

        if (meter.Version is { } version && (version.Length > MetricsWireLimits.MaxNameLength || !MeterText.IsWellFormed(version)))
        {
            return $"the meter version is not text or is longer than {MetricsWireLimits.MaxNameLength} characters";
        }

        if (instrument.Name.Length > MetricsWireLimits.MaxNameLength || !MeterText.IsWellFormed(instrument.Name))
        {
            return $"the instrument name is not text or is longer than {MetricsWireLimits.MaxNameLength} characters";
        }

        if (instrument.Unit is { } unit && (unit.Length > MetricsWireLimits.MaxUnitLength || !MeterText.IsWellFormed(unit)))
        {
            return $"the unit is not text or is longer than {MetricsWireLimits.MaxUnitLength} characters";
        }

        if (instrument.Description is { } description && (description.Length > MetricsWireLimits.MaxDescriptionLength || !MeterText.IsWellFormed(description)))
        {
            return $"the description is not text or is longer than {MetricsWireLimits.MaxDescriptionLength} characters";
        }

        return null;
    }

    private static string? RefuseBoundaries(Instrument instrument, double[]? boundaries)
    {
        if (boundaries is not null && (boundaries.Length > MetricsWireLimits.MaxBucketBoundaries || boundaries.Any(boundary => !double.IsFinite(boundary))))
        {
            return $"it has more than {MetricsWireLimits.MaxBucketBoundaries} bucket boundaries or a boundary that is not a finite number";
        }

        if (boundaries is not null && boundaries.Zip(boundaries.Skip(1)).Any(pair => pair.Second <= pair.First))
        {
            return "its bucket boundaries are not strictly ascending as numbers of double precision";
        }

        if (instrument is Histogram<long> { Advice.HistogramBucketBoundaries: { } wide } && wide.Any(boundary => boundary > MetricsWireLimits.MaxExactInteger || boundary < -MetricsWireLimits.MaxExactInteger))
        {
            return $"it has a bucket boundary beyond ±{MetricsWireLimits.MaxExactInteger} (2^53), the limit of an integral instrument";
        }

        return null;
    }

    private static bool TryKind(Instrument instrument, out MetricInstrumentKind kind, out Type valueType)
    {
        kind = default;
        valueType = typeof(void);
        var type = instrument.GetType();
        if (!type.IsGenericType)
        {
            return false;
        }

        var definition = type.GetGenericTypeDefinition();
        valueType = type.GetGenericArguments()[0];
        if (definition == typeof(Counter<>))
        {
            kind = MetricInstrumentKind.Counter;
        }
        else if (definition == typeof(UpDownCounter<>))
        {
            kind = MetricInstrumentKind.UpDownCounter;
        }
        else if (definition == typeof(Histogram<>))
        {
            kind = MetricInstrumentKind.Histogram;
        }
        else if (definition == typeof(Gauge<>))
        {
            kind = MetricInstrumentKind.Gauge;
        }
        else if (definition == typeof(ObservableCounter<>))
        {
            kind = MetricInstrumentKind.ObservableCounter;
        }
        else if (definition == typeof(ObservableUpDownCounter<>))
        {
            kind = MetricInstrumentKind.ObservableUpDownCounter;
        }
        else if (definition == typeof(ObservableGauge<>))
        {
            kind = MetricInstrumentKind.ObservableGauge;
        }
        else
        {
            return false;
        }

        return true;
    }

    private static double[]? Boundaries(Instrument instrument) => instrument switch
    {
        Histogram<byte> histogram => ToDoubles(histogram.Advice?.HistogramBucketBoundaries),
        Histogram<short> histogram => ToDoubles(histogram.Advice?.HistogramBucketBoundaries),
        Histogram<int> histogram => ToDoubles(histogram.Advice?.HistogramBucketBoundaries),
        Histogram<long> histogram => ToDoubles(histogram.Advice?.HistogramBucketBoundaries),
        Histogram<float> histogram => ToDoubles(histogram.Advice?.HistogramBucketBoundaries),
        Histogram<double> histogram => ToDoubles(histogram.Advice?.HistogramBucketBoundaries),
        Histogram<decimal> histogram => ToDoubles(histogram.Advice?.HistogramBucketBoundaries),
        _ => null,
    };

    private static double[]? ToDoubles<T>(IReadOnlyList<T>? values)
        where T : struct, INumber<T> =>
        values?.Select(value => double.CreateTruncating(value)).ToArray();

    private static bool TryTags(IEnumerable<KeyValuePair<string, object?>>? tags, out MetricTag[] wire, out int cost, out string refusal)
    {
        wire = [];
        cost = 0;
        refusal = string.Empty;
        if (tags is null)
        {
            return true;
        }

        var list = tags.ToList();
        if (list.Count > MetricsWireLimits.MaxTagsPerSet)
        {
            refusal = $"more than {MetricsWireLimits.MaxTagsPerSet} tags";
            return false;
        }

        var converted = new MetricTag[list.Count];
        for (var index = 0; index < list.Count; index++)
        {
            var (key, rawValue) = (list[index].Key, list[index].Value);
            var value = MeterTagValue.From(rawValue).Resolve();
            if (key is null || key.Length > MetricsWireLimits.MaxTagKeyLength || !MeterText.IsWellFormed(key))
            {
                refusal = $"a tag key that is not text or is longer than {MetricsWireLimits.MaxTagKeyLength} characters";
                return false;
            }

            if (key == MetricsWireLimits.ReservedTagKey)
            {
                refusal = $"the tag key {MetricsWireLimits.ReservedTagKey}, which the backend reserves for the pool process";
                return false;
            }

            if (value.TextLength > MetricsWireLimits.MaxTagValueLength || !MeterText.IsWellFormed(value.Text))
            {
                refusal = $"a tag value that is not text or is longer than {MetricsWireLimits.MaxTagValueLength} characters";
                return false;
            }

            converted[index] = new MetricTag(key, value.ToElement());
            cost += TagOverheadBytes + (CharacterBytes * (key.Length + value.TextLength));
        }

        wire = converted;
        return true;
    }
}

internal sealed record DetachedState(
    InstrumentState State,
    bool Completed,
    Dictionary<MeterTagSet, double>? Totals,
    Dictionary<MeterTagSet, List<double>>? Spread,
    List<KeyValuePair<MeterTagSet, double>>? Samples);

internal sealed class FlushItem
{
    public FlushItem(MeterReportBuilder builder, DetachedState detached)
    {
        State = detached.State;
        Completed = detached.Completed;
        Points = [];
        if (detached.Totals is not null)
        {
            foreach (var (tags, value) in detached.Totals)
            {
                Add(builder, tags, value);
            }
        }

        if (detached.Spread is not null)
        {
            foreach (var (tags, values) in detached.Spread)
            {
                foreach (var value in values)
                {
                    Add(builder, tags, value);
                }
            }
        }

        if (detached.Samples is not null)
        {
            foreach (var (tags, value) in detached.Samples)
            {
                Add(builder, tags, value);
            }
        }

        IsObservation = State.Shape == MeterShape.Observed && (Points.Count > 0 || (!Completed && State.BackendHoldsSamples));
    }

    public InstrumentState State { get; }

    public bool Completed { get; }

    public bool IsObservation { get; }

    public List<KeyValuePair<MeterTagSet, double>> Points { get; }

    private void Add(MeterReportBuilder builder, MeterTagSet tags, double value)
    {
        if (double.IsFinite(value))
        {
            Points.Add(new KeyValuePair<MeterTagSet, double>(tags, value));
        }
        else
        {
            builder.CountDropped(1);
        }
    }
}

internal sealed class PendingReport(
    MetricsReport wire,
    IReadOnlyList<MeterState> meters,
    IReadOnlyList<InstrumentState> instruments,
    IReadOnlyList<InstrumentState> completed,
    IReadOnlyList<(InstrumentState State, bool HasSamples)> observed,
    long lost)
{
    public MetricsReport Wire { get; } = wire;

    public IReadOnlyList<MeterState> Meters { get; } = meters;

    public IReadOnlyList<InstrumentState> Instruments { get; } = instruments;

    public IReadOnlyList<InstrumentState> Completed { get; } = completed;

    public IReadOnlyList<(InstrumentState State, bool HasSamples)> Observed { get; } = observed;

    public long Lost { get; } = lost;
}

internal sealed class MeterFlush
{
    private readonly MeterReportBuilder builder;
    private readonly List<FlushItem> items;
    private int itemIndex;
    private int pointIndex;
    private bool started;

    public MeterFlush(MeterReportBuilder builder, List<FlushItem> items)
    {
        this.builder = builder;
        this.items = items;
    }

    public PendingReport? NextReport()
    {
        var assembly = new ReportAssembly();
        while (itemIndex < items.Count)
        {
            if (!Fill(assembly, items[itemIndex]))
            {
                break;
            }

            itemIndex++;
            pointIndex = 0;
        }

        var first = !started;
        started = true;
        if (assembly.IsEmpty && !(first && builder.PendingDropped > 0))
        {
            return null;
        }

        return assembly.Seal(builder.TakeDropped(), builder.Incarnation);
    }

    public static void Answered(PendingReport report)
    {
        foreach (var instrument in report.Instruments)
        {
            instrument.Declared = true;
        }

        foreach (var instrument in report.Completed)
        {
            instrument.Retired = true;
        }

        foreach (var (state, hasSamples) in report.Observed)
        {
            state.BackendHoldsSamples = hasSamples;
        }
    }

    public void Failed(PendingReport report)
    {
        foreach (var (state, hasSamples) in report.Observed)
        {
            state.BackendHoldsSamples |= hasSamples;
        }

        builder.CountDropped(report.Wire.Dropped + report.Lost);
    }

    private bool Fill(ReportAssembly assembly, FlushItem item)
    {
        var state = item.State;
        if (item.IsObservation)
        {
            return FillObservation(assembly, item);
        }

        while (pointIndex < item.Points.Count)
        {
            var point = item.Points[pointIndex];
            var cost = assembly.DeclarationCost(state) + MeterReportBuilder.PointOverheadBytes + point.Key.Cost;
            if (!assembly.IsEmpty && assembly.Bytes + cost > MetricsWireLimits.MaxReportBytes)
            {
                return false;
            }

            assembly.Declare(state);
            assembly.AddPoint(state, point);
            pointIndex++;
        }

        var tail = assembly.DeclarationCost(state) + (item.Completed ? MeterReportBuilder.CompletedIdBytes : 0);
        if (!assembly.IsEmpty && assembly.Bytes + tail > MetricsWireLimits.MaxReportBytes)
        {
            return false;
        }

        assembly.Declare(state);
        if (item.Completed)
        {
            assembly.Complete(state);
        }

        return true;
    }

    private bool FillObservation(ReportAssembly assembly, FlushItem item)
    {
        var state = item.State;
        var cost = assembly.DeclarationCost(state) + MeterReportBuilder.RecordOverheadBytes + (item.Completed ? MeterReportBuilder.CompletedIdBytes : 0);
        foreach (var sample in item.Points)
        {
            cost += MeterReportBuilder.PointOverheadBytes + sample.Key.Cost;
        }

        if (!assembly.IsEmpty && assembly.Bytes + cost > MetricsWireLimits.MaxReportBytes)
        {
            return false;
        }

        assembly.Declare(state);
        assembly.Reserve(MeterReportBuilder.RecordOverheadBytes);
        var samples = new List<MetricSample>(item.Points.Count);
        foreach (var sample in item.Points)
        {
            var sampleCost = MeterReportBuilder.PointOverheadBytes + sample.Key.Cost;
            if (assembly.Bytes + sampleCost > MetricsWireLimits.MaxReportBytes)
            {
                break;
            }

            assembly.Reserve(sampleCost);
            samples.Add(new MetricSample(sample.Key.ToWire(), sample.Value));
        }

        builder.CountDropped(item.Points.Count - samples.Count);
        assembly.AddObservation(state, samples);
        if (item.Completed)
        {
            assembly.Complete(state);
        }

        return true;
    }

    private sealed class ReportAssembly
    {
        private readonly List<MetricMeter> meters = [];
        private readonly List<MetricInstrument> instruments = [];
        private readonly List<MetricPoint> points = [];
        private readonly List<MetricObservation> observations = [];
        private readonly List<int> completedIds = [];
        private readonly List<MeterState> meterStates = [];
        private readonly List<InstrumentState> instrumentStates = [];
        private readonly List<InstrumentState> completedStates = [];
        private readonly List<(InstrumentState State, bool HasSamples)> observed = [];
        private long lost;

        public int Bytes { get; private set; } = MeterReportBuilder.ReportOverheadBytes;

        public bool IsEmpty => meters.Count == 0 && instruments.Count == 0 && points.Count == 0 && observations.Count == 0 && completedIds.Count == 0;

        public int DeclarationCost(InstrumentState state)
        {
            if (state.Declared || instrumentStates.Contains(state))
            {
                return 0;
            }

            return state.Cost + (meterStates.Contains(state.Meter) ? 0 : state.Meter.Cost);
        }

        public void Reserve(int bytes) => Bytes += bytes;

        public void Declare(InstrumentState state)
        {
            state.Offered = true;
            if (!state.Declared && !instrumentStates.Contains(state))
            {
                if (!meterStates.Contains(state.Meter))
                {
                    meterStates.Add(state.Meter);
                    meters.Add(state.Meter.Wire);
                    Bytes += state.Meter.Cost;
                }

                instrumentStates.Add(state);
                instruments.Add(state.Wire);
                Bytes += state.Cost;
            }
        }

        public void AddPoint(InstrumentState state, KeyValuePair<MeterTagSet, double> point)
        {
            points.Add(new MetricPoint(state.Id, point.Key.ToWire(), point.Value));
            Bytes += MeterReportBuilder.PointOverheadBytes + point.Key.Cost;
            lost++;
        }

        public void AddObservation(InstrumentState state, List<MetricSample> samples)
        {
            observations.Add(new MetricObservation(state.Id, samples));
            observed.Add((state, samples.Count > 0));
            lost += samples.Count;
        }

        public void Complete(InstrumentState state)
        {
            completedIds.Add(state.Id);
            completedStates.Add(state);
            Bytes += MeterReportBuilder.CompletedIdBytes;
        }

        public PendingReport Seal(long dropped, Guid incarnation) =>
            new(new MetricsReport(meters, instruments, points, observations, completedIds, dropped, incarnation), meterStates, instrumentStates, completedStates, observed, lost);
    }
}
