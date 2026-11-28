namespace Reeve.PluginAbstractions;

/// <summary>OPTIONAL: receives adapter observations for sessions this process does not hold. On the holder
/// the host keeps calling IAdapterDataFrameIngestor / IAdapterTelemetryIngestor only.</summary>
public interface IAdapterObservationConsumer
{
    /// <summary>Plugin-private DATA kinds to replicate, read once per session and constant for a plugin version.
    /// Entries naming state, discovered or snapshot are ignored: ObservedTelemetry governs those.</summary>
    IReadOnlySet<string> ObservedDataKinds { get; }

    /// <summary>Well-known frames to replicate, each a separate opt-in.</summary>
    ObservedTelemetry ObservedTelemetry { get; }

    /// <summary>Pure, idempotent state application in stream order, never concurrent with this instance's ingestor; may
    /// repeat after a checkpoint restore. MUST NOT call effectful facades (device events, commands, KV replies) or the local clock.</summary>
    ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct);

    /// <summary>Observations may be missing on this replica, including when it is the owner
    /// (<see cref="ObservationGapReason.OwnerIncomplete"/>).</summary>
    ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct);
}

/// <summary>Well-known adapter frames a plugin may opt in to replicating.</summary>
[Flags]
public enum ObservedTelemetry
{
    /// <summary>Nothing well-known is replicated.</summary>
    None = 0,
    /// <summary>DATA frames of kind <c>state</c>.</summary>
    State = 1,
    /// <summary>DATA frames of kind <c>discovered</c>.</summary>
    Discovered = 2,
    /// <summary>SNAPSHOT frames.</summary>
    Snapshot = 4,
}

/// <summary>A workload instance as a plugin sees it: the id plus the manifest workload id.</summary>
public sealed record WorkloadInstanceRef(Guid InstanceId, string WorkloadId);

/// <summary>One replicated adapter frame. FrameKind is the DATA kind, or state / discovered / snapshot for the well-known
/// frames; ReceivedAtUtc is the owner's receive time, NOT the device's; PayloadJson is verbatim.</summary>
public sealed record AdapterObservation(
    WorkloadInstanceRef Instance,
    Guid SessionId,
    long Sequence,
    string FrameKind,
    string PayloadJson,
    string MessageId,
    DateTimeOffset ReceivedAtUtc);

/// <summary>Observations may be missing for this instance on this replica.</summary>
public sealed record AdapterObservationGap(WorkloadInstanceRef Instance, ObservationGapReason Reason);

/// <summary>Why observations may be missing.</summary>
public enum ObservationGapReason
{
    /// <summary>This replica started without a complete checkpoint.</summary>
    ColdStart = 0,
    /// <summary>A sequence number was skipped within a session.</summary>
    SequenceJump = 1,
    /// <summary>Entries this replica had not read were trimmed away.</summary>
    TrimmedPast = 2,
    /// <summary>The session chain does not continue from what this replica last saw.</summary>
    ChainBroken = 3,
    /// <summary>The previous session ended without appending everything it acknowledged.</summary>
    SessionEndedUnclean = 4,
    /// <summary>An observation exceeded the entry size limit.</summary>
    EntryTooLarge = 5,
    /// <summary>The owner's writer queue overflowed.</summary>
    WriterOverflow = 6,
    /// <summary>The owner paused appending under Redis memory pressure.</summary>
    WriterPaused = 7,
    /// <summary>This replica's delivery queue overflowed.</summary>
    ReaderOverflow = 8,
    /// <summary>Redis restarted or failed over.</summary>
    RedisRestarted = 9,
    /// <summary>This replica owns the session but its state may be incomplete.</summary>
    OwnerIncomplete = 10,
    /// <summary>The owner is not replicating this instance, so nothing arrives for it while that lasts.</summary>
    NotReplicated = 11,
    /// <summary>This replica's plugin threw while applying an observation, so its state lacks that frame.</summary>
    ObserverFailed = 12,
}
