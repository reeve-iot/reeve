using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Reeve.Application.Telemetry;

public sealed class ObservationMetrics : IDisposable
{
    public const string MeterName = "Reeve.Workloads.Observation";

    public const string AppendedTotal = "reeve_workload_observations_appended_total";

    public const string BytesGauge = "reeve_workload_observation_bytes";

    public const string ShareBytesGauge = "reeve_workload_observation_share_bytes";

    public const string GapsTotal = "reeve_workload_observation_gaps_total";

    public const string BehindOwnerSeconds = "reeve_workload_observation_behind_owner_seconds";

    public const string PublishDelaySeconds = "reeve_workload_observation_publish_delay_seconds";

    public const string WriterPausedGauge = "reeve_workload_observation_writer_paused";

    public const string TransactionRetriesTotal = "reeve_workload_observation_transaction_retries_total";

    public const string ShareBelowMinGauge = "reeve_workload_observation_share_below_min";

    public const string BudgetNeededBytesGauge = "reeve_workload_observation_budget_needed_bytes";

    public const string HandoverSeconds = "reeve_workload_observation_handover_seconds";

    public const string DispatchGateWaitSeconds = "reeve_workload_observation_dispatch_gate_wait_seconds";

    public const string DispatchGateTimeoutsTotal = "reeve_workload_observation_dispatch_gate_timeouts_total";

    public const string SupersededClosesTotal = "reeve_workload_observation_superseded_closes_total";

    public const string TaintsTotal = "reeve_workload_observation_taints_total";

    public const string IncompleteGauge = "reeve_workload_observation_incomplete";

    public const string CheckpointBytes = "reeve_workload_observation_checkpoint_bytes";

    public const string CheckpointAgeSeconds = "reeve_workload_observation_checkpoint_age_seconds";

    public const string ReaderRoundsTotal = "reeve_workload_observation_reader_rounds_total";

    public const string HintsPublishedTotal = "reeve_workload_observation_hints_published_total";

    public const string ReaderModeGauge = "reeve_workload_observation_reader_mode";

    public const string OwnerSide = "owner";
    public const string ReplicaSide = "replica";
    public const string OomReason = "oom";
    public const string MaxmemoryKnob = "maxmemory";
    public const string TotalBudgetKnob = "total_budget";
    public const string PerStreamBudgetKnob = "per_stream_budget";

    internal const int MaxTrackedInstances = 1024;

    private static readonly double[] SecondBuckets = [0.005, 0.025, 0.1, 0.5, 1, 2.5, 5, 10, 30, 60];

    private readonly Meter meter;
    private readonly Counter<long> appended;
    private readonly Counter<long> gaps;
    private readonly Counter<long> transactionRetries;
    private readonly Counter<long> gateTimeouts;
    private readonly Counter<long> supersededCloses;
    private readonly Counter<long> taints;
    private readonly Histogram<double> behindOwner;
    private readonly Histogram<double> publishDelay;
    private readonly Histogram<double> handover;
    private readonly Histogram<double> gateWait;
    private readonly Histogram<double> checkpointAge;
    private readonly Histogram<long> checkpointBytes;
    private readonly UpDownCounter<long> writerPaused;
    private readonly ObservableGauge<long> bytes;
    private readonly ObservableGauge<long> shareBytes;
    private readonly ObservableGauge<int> incomplete;
    private readonly ObservableGauge<int> shareBelowMin;
    private readonly ObservableGauge<long> budgetNeeded;
    private readonly Counter<long> readerRounds;
    private readonly Counter<long> hintsPublished;
    private readonly ObservableGauge<int> readerMode;

    private readonly ConcurrentDictionary<Guid, Trimmed> measured = new();
    private readonly ConcurrentDictionary<(string Side, Guid Instance, Guid Holder), Holed> holed = new();
    private int belowMin;
    private BudgetNeed need = new(string.Empty, 0);
    private ModeReading? readerModeNow;

    public ObservationMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        meter = meterFactory.Create(MeterName);

        appended = meter.CreateCounter<long>(AppendedTotal,
            description: "Observation entries the owner appended. Labels: workload, kind.");
        gaps = meter.CreateCounter<long>(GapsTotal,
            description: "Observation gaps a replica reported to its plugin. Labels: workload, reason.");
        transactionRetries = meter.CreateCounter<long>(TransactionRetriesTotal,
            description: "Observation store attempts that did not commit and were tried again. Labels: operation.");
        gateTimeouts = meter.CreateCounter<long>(DispatchGateTimeoutsTotal,
            description: "Observation dispatch gate holders given up on after a waiter waited past the drain timeout.");
        supersededCloses = meter.CreateCounter<long>(SupersededClosesTotal,
            description: "Observation sessions closed because a newer one took the instance. Labels: workload, path.");
        taints = meter.CreateCounter<long>(TaintsTotal,
            description: "Observation chains marked as broken. Labels: source (not_replicating|alive_lost).");
        readerRounds = meter.CreateCounter<long>(ReaderRoundsTotal,
            description: "Rounds an observation reader ran. Labels: kind (full|dirty), cause.");
        hintsPublished = meter.CreateCounter<long>(HintsPublishedTotal,
            description: "Hints an observation owner handed to the cluster bus after appending entries. Labels: workload.");

        behindOwner = meter.CreateHistogram<double>(BehindOwnerSeconds, unit: "s",
            description: "How far behind the owner's high water a replica's observation view stands. Labels: workload.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = SecondBuckets });
        publishDelay = meter.CreateHistogram<double>(PublishDelaySeconds, unit: "s",
            description: "How long an observation waited between arriving at the gateway and reaching the stream. Labels: workload.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = SecondBuckets });
        handover = meter.CreateHistogram<double>(HandoverSeconds, unit: "s",
            description: "How long a new owner's observation handover took. Labels: workload, outcome.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = SecondBuckets });
        gateWait = meter.CreateHistogram<double>(DispatchGateWaitSeconds, unit: "s",
            description: "How long an entrant waited for an instance's observation dispatch gate. Labels: workload.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = SecondBuckets });
        checkpointAge = meter.CreateHistogram<double>(CheckpointAgeSeconds, unit: "s",
            description: "How old an observation checkpoint was when a replica read it. Labels: workload.",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = SecondBuckets });
        checkpointBytes = meter.CreateHistogram<long>(CheckpointBytes, unit: "By",
            description: "Bytes of an observation checkpoint the store accepted. Labels: workload.");

        writerPaused = meter.CreateUpDownCounter<long>(WriterPausedGauge,
            description: "Observation writers on this replica whose Redis refused their writes. Labels: reason (oom).");

        bytes = meter.CreateObservableGauge(BytesGauge, ObserveBytes, unit: "By",
            description: "Bytes an instance's observation stream and checkpoint hold. Labels: workload.");
        shareBytes = meter.CreateObservableGauge(ShareBytesGauge, ObserveShare, unit: "By",
            description: "The byte share one observation stream is trimmed to. Labels: workload.");
        incomplete = meter.CreateObservableGauge(IncompleteGauge, ObserveIncomplete,
            description: "Workload instances whose observation view is known to be holed. Labels: workload, side.");
        shareBelowMin = meter.CreateObservableGauge(ShareBelowMinGauge,
            () => Volatile.Read(ref belowMin),
            description: "One while the observation share is under MinShareBytes, zero otherwise.");
        budgetNeeded = meter.CreateObservableGauge(BudgetNeededBytesGauge, ObserveBudgetNeeded, unit: "By",
            description: "What the knob limiting the observation share must be raised to for MinShareBytes. Labels: knob.");
        readerMode = meter.CreateObservableGauge(ReaderModeGauge, ObserveReaderMode,
            description: "One for the mode and adaptive state this replica's observation reader runs in. Labels: mode, state.");
    }

    public void Dispose() => meter.Dispose();

    public void Appended(string workloadId, string kind)
    {
        if (string.IsNullOrEmpty(workloadId)) return;
        appended.Add(1, Tags(workloadId, "kind", kind ?? string.Empty));
    }

    public void Gap(string workloadId, string reason)
    {
        if (string.IsNullOrEmpty(workloadId)) return;
        gaps.Add(1, Tags(workloadId, "reason", reason ?? string.Empty));
    }

    public void TransactionRetry(string operation) =>
        transactionRetries.Add(1, new KeyValuePair<string, object?>("operation", operation ?? string.Empty));

    public void GateTimeout() => gateTimeouts.Add(1);

    public void SupersededClose(string workloadId, string path)
    {
        if (string.IsNullOrEmpty(workloadId)) return;
        supersededCloses.Add(1, Tags(workloadId, "path", path ?? string.Empty));
    }

    public void Taint(string source) =>
        taints.Add(1, new KeyValuePair<string, object?>("source", source ?? string.Empty));

    public void ReaderRound(string kind, string cause) =>
        readerRounds.Add(1, new KeyValuePair<string, object?>("kind", kind ?? string.Empty),
            new KeyValuePair<string, object?>("cause", cause ?? string.Empty));

    public void HintPublished(string workloadId)
    {
        if (string.IsNullOrEmpty(workloadId)) return;
        hintsPublished.Add(1, Tag(workloadId));
    }

    public void ReaderMode(string mode, string state) =>
        Volatile.Write(ref readerModeNow, new ModeReading(mode ?? string.Empty, state ?? string.Empty));

    public void BehindOwner(string workloadId, TimeSpan behind)
    {
        if (string.IsNullOrEmpty(workloadId)) return;
        behindOwner.Record(Seconds(behind), Tag(workloadId));
    }

    public void PublishDelay(string workloadId, TimeSpan delay)
    {
        if (string.IsNullOrEmpty(workloadId)) return;
        publishDelay.Record(Seconds(delay), Tag(workloadId));
    }

    public void Handover(string workloadId, string outcome, TimeSpan took)
    {
        if (string.IsNullOrEmpty(workloadId)) return;
        handover.Record(Seconds(took), Tags(workloadId, "outcome", outcome ?? string.Empty));
    }

    public void GateWait(string workloadId, TimeSpan waited)
    {
        if (string.IsNullOrEmpty(workloadId)) return;
        gateWait.Record(Seconds(waited), Tag(workloadId));
    }

    public void CheckpointWritten(string workloadId, long byteCount)
    {
        if (string.IsNullOrEmpty(workloadId)) return;
        checkpointBytes.Record(Math.Max(0, byteCount), Tag(workloadId));
    }

    public void CheckpointRead(string workloadId, TimeSpan age)
    {
        if (string.IsNullOrEmpty(workloadId)) return;
        checkpointAge.Record(Seconds(age), Tag(workloadId));
    }

    public void WriterPaused(string reason, bool paused) =>
        writerPaused.Add(paused ? 1 : -1, new KeyValuePair<string, object?>("reason", reason ?? string.Empty));

    public void Measured(Guid instanceId, Guid holder, string workloadId, long byteCount, long shareByteCount)
    {
        if (string.IsNullOrEmpty(workloadId)) return;
        if (!measured.ContainsKey(instanceId) && measured.Count >= MaxTrackedInstances) return;
        measured[instanceId] = new Trimmed(workloadId, holder, Math.Max(0, byteCount), Math.Max(0, shareByteCount));
    }

    public void ForgetMeasured(Guid instanceId, Guid holder)
    {
        if (measured.TryGetValue(instanceId, out var entry) && entry.Holder == holder)
            measured.TryRemove(new KeyValuePair<Guid, Trimmed>(instanceId, entry));
    }

    public void Incomplete(string side, Guid instanceId, Guid holder, string workloadId, bool holedNow)
    {
        if (string.IsNullOrEmpty(workloadId)) return;
        var key = (side, instanceId, holder);
        if (!holed.ContainsKey(key) && holed.Count >= MaxTrackedInstances) return;
        holed[key] = new Holed(workloadId, holedNow);
    }

    public void ForgetIncomplete(string side, Guid instanceId, Guid holder) => holed.TryRemove((side, instanceId, holder), out _);

    public void Budget(bool shareBelowMinimum, string knob, long neededBytes)
    {
        Volatile.Write(ref belowMin, shareBelowMinimum ? 1 : 0);
        Volatile.Write(ref need, shareBelowMinimum ? new BudgetNeed(knob ?? string.Empty, Math.Max(0, neededBytes))
            : new BudgetNeed(string.Empty, 0));
    }

    private IEnumerable<Measurement<long>> ObserveBytes()
    {
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var entry in measured.Values)
            totals[entry.WorkloadId] = totals.GetValueOrDefault(entry.WorkloadId) + entry.Bytes;
        foreach (var (workloadId, total) in totals)
            yield return new Measurement<long>(total, Tag(workloadId));
    }

    private IEnumerable<Measurement<long>> ObserveShare()
    {
        var shares = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var entry in measured.Values)
            shares[entry.WorkloadId] = Math.Max(shares.GetValueOrDefault(entry.WorkloadId), entry.ShareBytes);
        foreach (var (workloadId, share) in shares)
            yield return new Measurement<long>(share, Tag(workloadId));
    }

    private IEnumerable<Measurement<long>> ObserveBudgetNeeded()
    {
        var now = Volatile.Read(ref need);
        foreach (var knob in (string[])[MaxmemoryKnob, TotalBudgetKnob, PerStreamBudgetKnob])
            yield return new Measurement<long>(knob == now.Knob ? now.Bytes : 0,
                new KeyValuePair<string, object?>("knob", knob));
    }

    private IEnumerable<Measurement<int>> ObserveIncomplete()
    {
        var instances = new Dictionary<(string Workload, string Side), HashSet<Guid>>();
        foreach (var (key, entry) in holed)
        {
            var at = (entry.WorkloadId, key.Side);
            if (!instances.TryGetValue(at, out var set)) instances[at] = set = [];
            if (entry.Value) set.Add(key.Instance);
        }

        foreach (var (at, set) in instances)
            yield return new Measurement<int>(set.Count,
                new KeyValuePair<string, object?>("workload", at.Workload),
                new KeyValuePair<string, object?>("side", at.Side));
    }

    private IEnumerable<Measurement<int>> ObserveReaderMode() =>
        Volatile.Read(ref readerModeNow) is { } reading
            ? [new Measurement<int>(1, new KeyValuePair<string, object?>("mode", reading.Mode),
                new KeyValuePair<string, object?>("state", reading.State))]
            : [];

    private static double Seconds(TimeSpan span) => span > TimeSpan.Zero ? span.TotalSeconds : 0;

    private static KeyValuePair<string, object?> Tag(string workloadId) => new("workload", workloadId);

    private static TagList Tags(string workloadId, string name, string value) =>
        new() { { "workload", workloadId }, { name, value } };

    private readonly record struct Trimmed(string WorkloadId, Guid Holder, long Bytes, long ShareBytes);

    private readonly record struct Holed(string WorkloadId, bool Value);

    private sealed record BudgetNeed(string Knob, long Bytes);

    private sealed record ModeReading(string Mode, string State);
}
