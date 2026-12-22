using Reeve.Contracts;

namespace Reeve.Mobile.Core.BabyMonitor;

public enum ReadinessLight { Red, Amber, Green, Info }

public sealed record ReadinessItem(string Id, ReadinessLight Light, string Title, string Detail, ReadinessFix? Fix);

public static class AlarmReadinessEvaluator
{
    public const string NotificationsId = "notifications";
    public const string FullScreenId = "full-screen";
    public const string ExactAlarmsId = "exact-alarms";
    public const string BatteryId = "battery";
    public const string VolumeId = "volume";
    public const string DoNotDisturbId = "dnd";
    public const string PolicyAccessId = "policy-access";
    public const string TimeLimitedIdPrefix = "time-limited:";
    public const string DetectionLimitId = "detection-limit";
    public const string QuietProblemsId = "quiet-problems";
    public const string NotMedicalId = "not-medical";

    public static IReadOnlyList<ReadinessItem> Evaluate(
        AlarmReadinessFacts facts,
        IReadOnlyList<BabyMonitorMyProfileResponse> profiles,
        BabyMonitorPhoneSettings settings)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(settings);

        var items = new List<ReadinessItem>
        {
            Notifications(facts),
            Simple(
                FullScreenId,
                facts.FullScreenIntentAllowed == false,
                "Full-screen alarm",
                "The alarm can open over the lock screen.",
                "Full-screen alarms are not allowed, so a ring only shows as a notification.",
                ReadinessFix.FullScreenIntent),
            Simple(
                ExactAlarmsId,
                facts.ExactAlarmsAllowed == false,
                "Exact alarms",
                "The safety check that reports a stopped monitor can fire on time.",
                "Exact alarms are not allowed, so a stopped monitor may not be reported on time.",
                ReadinessFix.ExactAlarms),
            Simple(
                BatteryId,
                !facts.IgnoringBatteryOptimizations,
                "Battery optimisation",
                "Reeve is exempt from battery optimisation.",
                "Battery optimisation can stop the monitor silently, which is the commonest way phones fail at this.",
                ReadinessFix.BatteryOptimization),
            Volume(facts, settings),
            DoNotDisturb(facts),
            facts.NotificationPolicyAccess
                ? new ReadinessItem(PolicyAccessId, ReadinessLight.Green, "Notification-policy access", "Granted.", null)
                : new ReadinessItem(
                    PolicyAccessId,
                    ReadinessLight.Amber,
                    "Notification-policy access",
                    "Optional. Without it the alarm notification may be hidden in some Do Not Disturb modes.",
                    ReadinessFix.NotificationPolicyAccess),
        };

        foreach (var profile in profiles.Where(profile => profile.CameraAccessTimeLimited))
        {
            items.Add(new ReadinessItem(
                TimeLimitedIdPrefix + profile.Id.ToString("D"),
                ReadinessLight.Amber,
                "Time-limited access",
                $"Your access to {profile.CameraName} is time-limited; the monitor stops when it ends.",
                null));
        }

        items.Add(new ReadinessItem(
            DetectionLimitId,
            ReadinessLight.Info,
            "Detection limit",
            "A camera that streams but whose events stopped looks like a quiet room.",
            null));
        items.Add(new ReadinessItem(
            QuietProblemsId,
            ReadinessLight.Info,
            "Quiet problems",
            "Connection and camera problems are quiet notifications that follow silent mode and Do Not Disturb. One that lasts 5 minutes also chimes once, unless the alarm settings turn that off.",
            null));
        items.Add(new ReadinessItem(
            NotMedicalId,
            ReadinessLight.Info,
            "Not a medical device",
            "The baby monitor is a convenience, not a medical device. Do not rely on it to keep anyone safe.",
            null));
        return items;
    }

    public static ReadinessLight Summary(IReadOnlyList<ReadinessItem> items)
    {
        var worst = ReadinessLight.Green;
        foreach (var item in items)
        {
            if (item.Light is ReadinessLight.Info)
            {
                continue;
            }

            if (item.Light < worst)
            {
                worst = item.Light;
            }
        }

        return worst;
    }

    private static ReadinessItem Notifications(AlarmReadinessFacts facts)
    {
        if (!facts.NotificationsAllowed)
        {
            return new ReadinessItem(NotificationsId, ReadinessLight.Red, "Notifications", "Notifications are turned off, so nothing can ring or warn.", ReadinessFix.Notifications);
        }

        if (!facts.AlertChannelEnabled)
        {
            var detail = facts.AlertChannelBlocked
                ? "The alarm notification category is turned off."
                : "The alarm notification category is set too low, so a ring would not open the full-screen alarm.";
            return new ReadinessItem(NotificationsId, ReadinessLight.Red, "Notifications", detail, ReadinessFix.AlertChannel);
        }

        return new ReadinessItem(NotificationsId, ReadinessLight.Green, "Notifications", "Alarm notifications are allowed.", null);
    }

    private static ReadinessItem Simple(string id, bool red, string title, string good, string bad, ReadinessFix fix)
        => red
            ? new ReadinessItem(id, ReadinessLight.Red, title, bad, fix)
            : new ReadinessItem(id, ReadinessLight.Green, title, good, null);

    private static ReadinessItem Volume(AlarmReadinessFacts facts, BabyMonitorPhoneSettings settings)
    {
        const string title = "Alarm volume";
        if (settings.Style == AlarmStyle.VibrationOnly)
        {
            return new ReadinessItem(VolumeId, ReadinessLight.Info, title, "Vibration only: a ring makes no sound.", null);
        }

        var level = AlarmVolume.Normalize(settings.VolumePercent);
        if (AlarmVolume.IsMuted(level))
        {
            return new ReadinessItem(VolumeId, ReadinessLight.Amber, title, "This phone's alarm volume is 0 %, so a ring makes no sound and only vibrates.", null);
        }

        return AlarmVolume.Reach(level, facts.AlarmVolume, facts.AlarmVolumeMax, facts.AlarmVolumeLowestStep) switch
        {
            AlarmVolumeReach.Silent => new ReadinessItem(
                VolumeId, ReadinessLight.Red, title, "The system alarm volume is zero, so a ring would be silent.", ReadinessFix.AlarmVolume),
            AlarmVolumeReach.BelowLevel => new ReadinessItem(
                VolumeId,
                ReadinessLight.Amber,
                title,
                $"The system alarm volume is below this phone's {level} %, so a ring plays at about {AlarmVolume.ReachedPercent(facts.AlarmVolume, facts.AlarmVolumeMax)} %.",
                ReadinessFix.AlarmVolume),
            _ => new ReadinessItem(VolumeId, ReadinessLight.Green, title, $"A ring plays at {level} %.", null),
        };
    }

    private static ReadinessItem DoNotDisturb(AlarmReadinessFacts facts)
    {
        const string title = "Do Not Disturb";
        if (facts.Dnd == DndFilter.TotalSilence
            || (facts.Dnd == DndFilter.Priority && facts.PriorityModeAllowsAlarms == false))
        {
            return new ReadinessItem(DoNotDisturbId, ReadinessLight.Red, title, "Do Not Disturb blocks alarms right now.", ReadinessFix.DoNotDisturb);
        }

        if (facts.Dnd == DndFilter.Unknown || (facts.Dnd == DndFilter.Priority && facts.PriorityModeAllowsAlarms is null))
        {
            return new ReadinessItem(DoNotDisturbId, ReadinessLight.Amber, title, "Reeve cannot tell whether Do Not Disturb lets alarms through.", ReadinessFix.DoNotDisturb);
        }

        return new ReadinessItem(DoNotDisturbId, ReadinessLight.Green, title, "Alarms get through Do Not Disturb.", null);
    }
}
