namespace Reeve.Mobile.Core.BabyMonitor;

public enum RuntimeNotice { AutoStop, StillOn, Orphaned, StoppedWhileClosed, Rebooted, Updated, Disabled }

public sealed record BabyMonitorText(string Title, string Body);

public static class BabyMonitorCopy
{
    public static BabyMonitorText Alarm(RingKind kind, string profileName, string? trigger, string? soundClass, DateTimeOffset at)
    {
        var time = at.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        return kind switch
        {
            RingKind.Episode when trigger == Reeve.Contracts.BabyMonitorTriggers.Motion
                => new($"Movement in {profileName}", $"Motion · {time}"),
            RingKind.Episode
                => new($"{SoundTitle(soundClass)} in {profileName}", $"Sound: {soundClass ?? "detected"} · {time}"),
            RingKind.Test => new($"Test alarm — {profileName}", "This is only a test"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "This ring has no alarm text."),
        };
    }

    public static BabyMonitorText Notice(NoticeKind kind, string profileName, string? subject) => kind switch
    {
        NoticeKind.Revoked => Title($"Baby monitor: you no longer have access to {profileName}"),
        NoticeKind.SessionLimit => Title($"Baby monitor: too many phones are watching {profileName}"),
        NoticeKind.ProfileChanged => Title($"{profileName}'s camera changed — the episode ended"),
        NoticeKind.MotionStuck => Title($"{profileName}: motion reported for 10 minutes — check the camera"),
        NoticeKind.Reminder => new($"Still active in {profileName}", "Answered; activity continues"),
        NoticeKind.Unanswered => new($"Still active in {profileName}", "Nobody has answered yet"),
        NoticeKind.TestRateLimited => Title("Wait a moment before another test"),
        NoticeKind.TestFailed => Title("The test alarm could not be sent"),
        NoticeKind.WriteOutcome => Title(subject ?? string.Empty),
        _ => Title("Baby monitor"),
    };

    public static BabyMonitorText Notice(RuntimeNotice kind, string? detail = null) => kind switch
    {
        RuntimeNotice.AutoStop => Title($"Baby monitor stopped at {detail ?? "the set time"}"),
        RuntimeNotice.StillOn => Title("Baby monitor still on (12 h)"),
        RuntimeNotice.Orphaned => Title("Baby monitor stopped — Reeve was closed"),
        RuntimeNotice.StoppedWhileClosed => new("Baby monitor stopped watching — Reeve was closed", "Open Reeve to start it again."),
        RuntimeNotice.Rebooted => Title("Baby monitor stopped — the phone restarted"),
        RuntimeNotice.Updated => new("Baby monitor stopped — Reeve was updated", "Open Reeve to start it again."),
        RuntimeNotice.Disabled => Title("Baby monitor turned off by the operator"),
        _ => Title("Baby monitor"),
    };

    public const string EnterFullScreen = "Full screen";
    public const string ExitFullScreen = "Exit full screen";

    public static string? Attention(string profileName, string? alarm, bool unanswered, bool cameraLost, bool pictureLost, bool soundLost)
    {
        var parts = new List<string>();
        if (alarm is not null)
        {
            parts.Add(alarm);
        }

        if (unanswered)
        {
            parts.Add("alarm not answered");
        }

        if (cameraLost)
        {
            parts.Add("camera offline");
        }

        if (pictureLost)
        {
            parts.Add("no picture");
        }

        if (soundLost)
        {
            parts.Add("nobody hears");
        }

        return parts.Count == 0 ? null : $"{profileName}: {string.Join(", ", parts)}";
    }

    public static BabyMonitorText DeadManProblem { get; } =
        new("Baby monitor is not watching — open Reeve", "Nothing has checked in for a while. Open Reeve to make sure it is watching.");

    public static BabyMonitorText Problem(IReadOnlyList<BabyMonitorProblemItem> items)
    {
        var lines = Causes(items);
        return lines.Count == 1
            ? new(lines[0], string.Empty)
            : new("Baby monitor needs attention", string.Join('\n', lines));
    }

    public static BabyMonitorText LossRing(IReadOnlyList<BabyMonitorProblemItem> items)
        => new("The baby monitor is not working", string.Join('\n', Causes(items)));

    private static List<string> Causes(IReadOnlyList<BabyMonitorProblemItem> items) => [.. items.Select(Line).Distinct()];

    private static string Line(BabyMonitorProblemItem item) => item.Kind switch
    {
        LossKind.SignInRequired => "Sign in to Reeve again",
        LossKind.EvaluatorStale => $"Not watching {item.ProfileName}",
        LossKind.CameraOffline => $"The camera in {item.ProfileName} is offline",
        LossKind.NotListening => $"Nobody hears {item.ProfileName} — check the sound source",
        LossKind.NoPicture => $"No picture from {item.ProfileName}",
        LossKind.CameraHealth => $"Camera problem in {item.ProfileName}",
        _ => "Lost the server",
    };

    private static BabyMonitorText Title(string title) => new(title, string.Empty);

    private static string SoundTitle(string? soundClass)
        => string.IsNullOrWhiteSpace(soundClass) ? "Sound" : char.ToUpperInvariant(soundClass[0]) + soundClass[1..];
}
