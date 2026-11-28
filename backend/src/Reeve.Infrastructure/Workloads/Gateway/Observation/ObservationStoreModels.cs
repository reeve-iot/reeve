namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

public enum ObservationDrop { None, TooLarge, Overflow, Paused }

public sealed record ObservationEntry(long Q, string Kind, string MessageId, long ReceivedAtMs, ObservationDrop Drop, byte[]? Payload);

public enum ObservationOpenStatus { Opened, Wait, Superseded }

public readonly record struct ObservationOpenResult(ObservationOpenStatus Status, StreamId OpenId, long Generation, bool PriorClosed,
    string? Nonce = null);

public enum ObservationWriteStatus { Ok, NotCurrent, Closed }

public sealed record ObservationAppendResult(
    ObservationWriteStatus Status,
    Guid? CurrentSession,
    long MeasuredBytes,
    bool Pending,
    StreamId? LastId,
    IReadOnlyList<(long Q, StreamId Id)> Ids);

public sealed record ObservationHeartbeatResult(
    ObservationWriteStatus Status,
    Guid? CurrentSession,
    long? MeasuredBytes,
    bool Pending);

public enum ObservationCheckpointStatus { Accepted, NotCurrent, Older, ResumeOutOfRange, TooLarge }

public sealed record ObservationCursor(
    Guid SessionId,
    long Generation,
    StreamId OpenId,
    StreamId LastId,
    long LastQ,
    long HighWaterQ,
    DateTimeOffset HighWaterAt,
    bool Closed,
    long? ClosedLast,
    DateTimeOffset? ClosedAt,
    string Tainted,
    string Pending,
    long? PendingGeneration,
    string Paused,
    long MaxEntryBytes,
    string Opt,
    long CheckpointRequestedAtMs);

public sealed record ObservationInstanceScan(Guid InstanceId, string Opt, bool Closed, DateTimeOffset? ClosedAt, Guid Session,
    DateTimeOffset? ReservedAt = null);

public sealed record ObservationCursorScan(IReadOnlyList<ObservationInstanceScan> Instances, bool Complete,
    IReadOnlyList<Guid> Orphans);

public sealed record ObservationCheckpointRecord(
    Guid SessionId,
    long Q,
    StreamId ResumeId,
    bool Complete,
    long Bytes,
    DateTimeOffset At,
    string Json);
