namespace Reeve.Application.BabyMonitor.Evaluation;

public enum BabyMonitorTrigger
{
    Sound,
    Motion,
}

public sealed record BabyMonitorEpisode(
    Guid Id,
    DateTimeOffset StartedAt,
    BabyMonitorTrigger Trigger,
    string? SoundClass,
    DateTimeOffset LastActivityAt,
    DateTimeOffset LastRingAt,
    int RingCount,
    Guid? AcknowledgedBy,
    DateTimeOffset? AcknowledgedAt)
{
    public bool IsAcknowledged => AcknowledgedAt is not null;
}

public sealed record BabyMonitorMachineState(
    int ProfileVersion,
    Guid? CameraDeviceId,
    IReadOnlyList<DateTimeOffset> RecentDetections,
    DateTimeOffset? MotionTrueSince,
    DateTimeOffset? LastMotionSampleAt,
    bool MotionStuck,
    BabyMonitorEpisode? Episode)
{
    public static BabyMonitorMachineState Initial(BabyMonitorRules rules) => new(rules.ProfileVersion, rules.CameraDeviceId, [], null, null, false, null);
}

public sealed record BabyMonitorRecentEvent(
    DateTimeOffset At,
    string Kind,
    string? Trigger,
    string? SoundClass,
    Guid? UserId,
    string? Reason);

public sealed record BabyMonitorStoredState(
    int SchemaVersion,
    BabyMonitorMachineState Machine,
    string Cursor,
    IReadOnlyList<BabyMonitorRecentEvent> Recent,
    Guid TickToken)
{
    public DateTimeOffset? LastCommittedAtUtc { get; init; }
    public BabyMonitorHealthState? Health { get; init; }
    public const int CurrentSchemaVersion = 1;
    public const string StreamOrigin = "0-0";
    public const int MaxRecent = 20;
}
