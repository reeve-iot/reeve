using Orleans;

namespace Reeve.Infrastructure.BabyMonitor;

[GenerateSerializer, Immutable, Alias("reeve.babyMonitor.RoomView")]
internal sealed record BabyMonitorRoomView
{
    [Id(0)]
    public DateTimeOffset At { get; init; }

    [Id(1)]
    public DateTimeOffset? EvaluatedAt { get; init; }

    [Id(2)]
    public BabyMonitorSavedEpisode? Episode { get; init; }

    [Id(3)]
    public string[] Health { get; init; } = [];

    [Id(4)]
    public BabyMonitorSavedEvent[] Recent { get; init; } = [];

    [Id(5)]
    public Dictionary<Guid, string> MemberNames { get; init; } = [];
}

[GenerateSerializer, Immutable, Alias("reeve.babyMonitor.Session")]
public sealed record BabyMonitorSession
{
    [Id(0)]
    public Guid SessionId { get; init; }

    [Id(1)]
    public Guid UserId { get; init; }

    [Id(2)]
    public string InstallationId { get; init; } = string.Empty;
}

[GenerateSerializer, Immutable, Alias("reeve.babyMonitor.SessionStart")]
internal sealed record BabyMonitorSessionStart
{
    [Id(0)]
    public BabyMonitorSessionStartOutcome Outcome { get; init; }

    [Id(1)]
    public Guid SessionId { get; init; }

    [Id(2)]
    public BabyMonitorRoomView? State { get; init; }
}

[GenerateSerializer, Alias("reeve.babyMonitor.SessionStartOutcome")]
internal enum BabyMonitorSessionStartOutcome { Started, NoProfile, LimitReached }

[GenerateSerializer, Alias("reeve.babyMonitor.SessionEnd")]
internal enum BabyMonitorSessionEnd { Ended, Missing, NotYours }

[GenerateSerializer, Alias("reeve.babyMonitor.TestAlert")]
internal enum BabyMonitorTestAlert { Sent, SessionUnknown, TooSoon }
