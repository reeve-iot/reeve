using Reeve.Application.Telemetry;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

public static class ObservationBudget
{
    public const long DerivedTotalCeilingBytes = 64 * WorkloadObservationReplicationOptions.MiB;

    public const long MinEntryCostBytes = 512;

    public const int MaxReplyCount = 10_000;

    public static int ReplyCount(WorkloadObservationReplicationOptions options, long maxEntryBytes, int instances)
    {
        ArgumentNullException.ThrowIfNull(options);
        var share = Math.Max(0, options.ReaderMaxReplyBytes) / Math.Max(1, instances);
        return (int)Math.Clamp(share / EntryCost(maxEntryBytes), 1, MaxReplyCount);
    }

    public static long EntryCost(long maxEntryBytes) =>
        Math.Max(MinEntryCostBytes, Math.Max(0, maxEntryBytes) + ObservationWriteQueue.EntryOverheadBytes);

    public static long Total(WorkloadObservationReplicationOptions options, int replicas) =>
        Total(options, options.RedisMaxmemoryBytes ?? 0, replicas);

    public static long Total(WorkloadObservationReplicationOptions options, long maxmemoryBytes, int replicas)
    {
        if (options.TotalBudgetBytes is { } explicitTotal) return explicitTotal;
        if (maxmemoryBytes <= 0) return DerivedTotalCeilingBytes;
        var derived = maxmemoryBytes / 100 * options.TotalBudgetPercentOfMaxmemory
                      - Math.Max(0, replicas) * options.ReaderMaxReplyBytes;
        return Math.Clamp(derived, 0, DerivedTotalCeilingBytes);
    }

    public static long Share(WorkloadObservationReplicationOptions options, long totalBytes, long instances) =>
        Math.Min(options.PerStreamBudgetBytes, Math.Max(0, totalBytes) / Math.Max(1, instances));

    public static long BatchLimit(WorkloadObservationReplicationOptions options, long shareBytes) =>
        Math.Max(1, Math.Min(options.MaxBatchBytes, shareBytes / 4));

    public static long EntryLimit(WorkloadObservationReplicationOptions options, long shareBytes, bool snapshot) =>
        Math.Min(snapshot ? options.MaxSnapshotBytes : options.MaxEntryBytes, shareBytes / 2);

    public static (string Knob, long Bytes) KnobForMinShare(WorkloadObservationReplicationOptions options, long instances,
        int replicas)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.PerStreamBudgetBytes < options.MinShareBytes)
            return (ObservationMetrics.PerStreamBudgetKnob, options.MinShareBytes);
        var total = TotalForMinShare(options, instances);
        if (options.TotalBudgetBytes is not null || options.RedisMaxmemoryBytes is null || total > DerivedTotalCeilingBytes)
            return (ObservationMetrics.TotalBudgetKnob, total);
        return (ObservationMetrics.MaxmemoryKnob, MaxmemoryForMinShare(options, instances, replicas));
    }

    public static long MaxmemoryForMinShare(WorkloadObservationReplicationOptions options, long instances, int replicas)
    {
        var total = TotalForMinShare(options, instances) + Math.Max(0, replicas) * options.ReaderMaxReplyBytes;
        return (long)Math.Ceiling(total * 100.0 / options.TotalBudgetPercentOfMaxmemory) + 100;
    }

    public static long TotalForMinShare(WorkloadObservationReplicationOptions options, long instances) =>
        options.MinShareBytes * Math.Max(1, instances);
}
