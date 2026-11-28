namespace Reeve.Mobile.Core.BabyMonitor;

public static class BabyMonitorPresentation
{
    public static BabyMonitorAlarmContent? Alarm(MonitorSession session, int slot, DateTimeOffset localAtOrigin)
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

        if (session is { OpenEpisodeId: { } episode, Heard: { } heard }
            && session.AckLocal != episode && heard.EpisodeId == episode
            && (!session.OpenAcknowledged || session.RungEpisode == episode))
        {
            var text = BabyMonitorCopy.Alarm(RingKind.Episode, session.ProfileName, session.OpenTrigger, session.OpenSoundClass, localAtOrigin + heard.At);
            return new BabyMonitorAlarmContent(session.ProfileId, RingKind.Episode, episode, text.Title, text.Body, slot);
        }

        return null;
    }

    public static BabyMonitorProblemContent? Problem(IReadOnlyList<MonitorSession> sessions)
    {
        var items = sessions
            .Where(session => session.Lifecycle != MonitorLifecycle.Off && session.Loss is not null)
            .Select(session => new BabyMonitorProblemItem(session.ProfileId, session.ProfileName, session.Loss!.Kind, session.Loss.Alerts))
            .ToList();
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
}
