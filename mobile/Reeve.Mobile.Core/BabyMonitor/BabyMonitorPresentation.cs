namespace Reeve.Mobile.Core.BabyMonitor;

public static class BabyMonitorPresentation
{
    public static BabyMonitorAlarmContent? Alarm(MonitorSession session, int slot, DateTimeOffset localAtOrigin, IReadOnlyList<MonitorSession> rooms)
    {
        if (session.Lifecycle == MonitorLifecycle.Off)
        {
            return null;
        }

        if (session.Ring is { Kind: RingKind.Test } test)
        {
            var text = BabyMonitorCopy.Alarm(RingKind.Test, session.ProfileName, null, null, localAtOrigin + test.StartedAt);
            return new BabyMonitorAlarmContent(session.ProfileId, RingKind.Test, null, text.Title, text.Body, slot);
        }

        if (session.Ring is { Kind: RingKind.Lost })
        {
            var text = BabyMonitorCopy.LossRing(Problems(rooms));
            return new BabyMonitorAlarmContent(session.ProfileId, RingKind.Lost, null, text.Title, text.Body, slot);
        }

        if (AwaitsAnswer(session) && session is { OpenEpisodeId: { } episode, Heard: { } heard })
        {
            var text = BabyMonitorCopy.Alarm(RingKind.Episode, session.ProfileName, session.OpenTrigger, session.OpenSoundClass, localAtOrigin + heard.At);
            return new BabyMonitorAlarmContent(session.ProfileId, RingKind.Episode, episode, text.Title, text.Body, slot);
        }

        return null;
    }

    public static bool HasAlarm(MonitorSession session)
        => session.Lifecycle != MonitorLifecycle.Off && (session.Ring is { Kind: RingKind.Test } || AwaitsAnswer(session));

    public static BabyMonitorProblemContent? Problem(IReadOnlyList<MonitorSession> sessions)
    {
        var items = Problems(sessions);
        if (items.Count == 0)
        {
            return null;
        }

        var text = BabyMonitorCopy.Problem(items);
        return new BabyMonitorProblemContent(items, text.Title, text.Body);
    }

    public static bool Same(BabyMonitorProblemContent? a, BabyMonitorProblemContent? b)
        => a is null || b is null
            ? a is null && b is null
            : a.Title == b.Title && a.Body == b.Body && a.Items.SequenceEqual(b.Items);

    private static bool AwaitsAnswer(MonitorSession session)
        => session is { OpenEpisodeId: { } episode, Heard: { } heard }
            && session.AckLocal != episode && heard.EpisodeId == episode
            && (!session.OpenAcknowledged || session.RungEpisode == episode);

    private static List<BabyMonitorProblemItem> Problems(IReadOnlyList<MonitorSession> sessions) => [.. sessions
        .Where(session => session.Lifecycle != MonitorLifecycle.Off && session.Loss is not null)
        .Select(session => new BabyMonitorProblemItem(session.ProfileId, session.ProfileName, session.Loss!.Kind, session.Loss.Alerts))];
}
