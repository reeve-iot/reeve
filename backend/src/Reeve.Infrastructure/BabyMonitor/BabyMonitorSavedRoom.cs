using Orleans;
using Reeve.Application.BabyMonitor.Evaluation;

namespace Reeve.Infrastructure.BabyMonitor;

[GenerateSerializer, Alias("reeve.babyMonitor.SavedRoom")]
internal sealed class BabyMonitorSavedRoom
{
    [Id(0)]
    public int ProfileVersion { get; init; }

    [Id(1)]
    public Guid? CameraDeviceId { get; init; }

    [Id(2)]
    public BabyMonitorSavedEpisode? Episode { get; init; }

    [Id(3)]
    public BabyMonitorSavedEvent[] Recent { get; init; } = [];

    public static BabyMonitorSavedRoom From(BabyMonitorMachineState machine, IReadOnlyList<BabyMonitorRecentEvent> recent) => new()
    {
        ProfileVersion = machine.ProfileVersion,
        CameraDeviceId = machine.CameraDeviceId,
        Episode = machine.Episode is { } episode ? BabyMonitorSavedEpisode.From(episode) : null,
        Recent = [.. recent.Select(BabyMonitorSavedEvent.From)],
    };

    public BabyMonitorMachineState ToMachine() =>
        new(ProfileVersion, CameraDeviceId, [], null, null, false, Episode?.ToEpisode());
}

[GenerateSerializer, Immutable, Alias("reeve.babyMonitor.SavedEpisode")]
internal sealed record BabyMonitorSavedEpisode
{
    [Id(0)]
    public Guid Id { get; init; }

    [Id(1)]
    public DateTimeOffset StartedAt { get; init; }

    [Id(2)]
    public bool FromSound { get; init; }

    [Id(3)]
    public string? SoundClass { get; init; }

    [Id(4)]
    public DateTimeOffset LastActivityAt { get; init; }

    [Id(5)]
    public DateTimeOffset LastRingAt { get; init; }

    [Id(6)]
    public int RingCount { get; init; }

    [Id(7)]
    public Guid? AcknowledgedBy { get; init; }

    [Id(8)]
    public DateTimeOffset? AcknowledgedAt { get; init; }

    public static BabyMonitorSavedEpisode From(BabyMonitorEpisode episode) => new()
    {
        Id = episode.Id,
        StartedAt = episode.StartedAt,
        FromSound = episode.Trigger == BabyMonitorTrigger.Sound,
        SoundClass = episode.SoundClass,
        LastActivityAt = episode.LastActivityAt,
        LastRingAt = episode.LastRingAt,
        RingCount = episode.RingCount,
        AcknowledgedBy = episode.AcknowledgedBy,
        AcknowledgedAt = episode.AcknowledgedAt,
    };

    public BabyMonitorEpisode ToEpisode() => new(
        Id, StartedAt, FromSound ? BabyMonitorTrigger.Sound : BabyMonitorTrigger.Motion, SoundClass,
        LastActivityAt, LastRingAt, RingCount, AcknowledgedBy, AcknowledgedAt);
}

[GenerateSerializer, Immutable, Alias("reeve.babyMonitor.SavedEvent")]
internal sealed record BabyMonitorSavedEvent
{
    [Id(0)]
    public DateTimeOffset At { get; init; }

    [Id(1)]
    public string Kind { get; init; } = string.Empty;

    [Id(2)]
    public string? Trigger { get; init; }

    [Id(3)]
    public string? SoundClass { get; init; }

    [Id(4)]
    public Guid? UserId { get; init; }

    [Id(5)]
    public string? Reason { get; init; }

    public static BabyMonitorSavedEvent From(BabyMonitorRecentEvent item) => new()
    {
        At = item.At, Kind = item.Kind, Trigger = item.Trigger, SoundClass = item.SoundClass, UserId = item.UserId, Reason = item.Reason,
    };

    public BabyMonitorRecentEvent ToEvent() => new(At, Kind, Trigger, SoundClass, UserId, Reason);
}
