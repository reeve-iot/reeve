using Reeve.Application.BabyMonitor.Evaluation;
using Reeve.Contracts;

namespace Reeve.Infrastructure.BabyMonitor;

internal static class BabyMonitorRoomMessages
{
    public const int MaxRecentEvents = 20;

    public static BabyMonitorMessage For(BabyMonitorProfileSnapshot profile, BabyMonitorEffect effect, DateTimeOffset now) => effect.Kind switch
    {
        BabyMonitorEffectKind.Alert => new BabyMonitorMessage(profile.Id, BabyMonitorMessageKinds.Alert, now)
        {
            ProfileName = profile.Name,
            EpisodeId = effect.Episode?.Id,
            RingCount = effect.Episode?.RingCount,
            Trigger = effect.Episode is { } episode ? TriggerOf(episode.Trigger) : null,
            SoundClass = effect.Episode?.SoundClass,
        },
        BabyMonitorEffectKind.Reminder => new BabyMonitorMessage(profile.Id, BabyMonitorMessageKinds.Reminder, now)
        {
            EpisodeId = effect.Episode?.Id,
            RingCount = effect.Episode?.RingCount,
        },
        BabyMonitorEffectKind.Acknowledged => new BabyMonitorMessage(profile.Id, BabyMonitorMessageKinds.Acknowledged, now)
        {
            EpisodeId = effect.Episode?.Id,
            SubjectUserId = effect.UserId,
            SubjectDisplayName = effect.UserId is { } userId ? profile.Members.GetValueOrDefault(userId) : null,
        },
        BabyMonitorEffectKind.Ended => new BabyMonitorMessage(profile.Id, BabyMonitorMessageKinds.Ended, now)
        {
            EpisodeId = effect.Episode?.Id,
            Reason = effect.Reason,
        },
        _ => new BabyMonitorMessage(profile.Id, BabyMonitorMessageKinds.Health, now) { Reason = effect.Reason },
    };

    public static BabyMonitorRecentEvent? RecentEventOf(BabyMonitorEffect effect, DateTimeOffset now) => effect switch
    {
        { Kind: BabyMonitorEffectKind.Alert, Episode: { RingCount: 1 } started } => new BabyMonitorRecentEvent(
            started.StartedAt, BabyMonitorRecentEventKinds.EpisodeStarted, TriggerOf(started.Trigger), started.SoundClass, null, null),
        { Kind: BabyMonitorEffectKind.Acknowledged } => new BabyMonitorRecentEvent(
            effect.Episode?.AcknowledgedAt ?? now, BabyMonitorRecentEventKinds.Acknowledged, null, null, effect.UserId, null),
        { Kind: BabyMonitorEffectKind.Ended } => new BabyMonitorRecentEvent(
            now, BabyMonitorRecentEventKinds.Ended, null, null, null, effect.Reason),
        _ => null,
    };

    public static string TriggerOf(BabyMonitorTrigger trigger) =>
        trigger == BabyMonitorTrigger.Sound ? BabyMonitorTriggers.Sound : BabyMonitorTriggers.Motion;
}
