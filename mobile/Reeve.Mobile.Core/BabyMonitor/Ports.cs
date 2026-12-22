namespace Reeve.Mobile.Core.BabyMonitor;

public enum AlarmSound { SystemAlarm, Chime, Pulse }
public enum AlarmStyle { SoundAndVibration, VibrationOnly }

public sealed record BabyMonitorPhoneSettings(
    AlarmStyle Style,
    AlarmSound Sound,
    TimeOnly? AutoStopAt,
    int VolumePercent = AlarmVolume.DefaultPercent,
    bool RingWhenBroken = true)
{
    public static BabyMonitorPhoneSettings Default { get; } = new(AlarmStyle.SoundAndVibration, AlarmSound.SystemAlarm, null);
}

public interface IAlarmPlayer
{
    void Play(BabyMonitorPhoneSettings settings, TimeSpan maxDuration);

    void Stop();

    void Preview(BabyMonitorPhoneSettings settings);

    bool IsPlaying { get; }
}

public interface IDeadManSwitch
{
    void Arm(DateTimeOffset fireAtUtc);

    void Disarm();
}

public interface IWakeLock
{
    void Acquire();

    void Release();
}

public enum DndFilter { Off, Priority, AlarmsOnly, TotalSilence, Unknown }

public sealed record AlarmReadinessFacts(
    bool NotificationsAllowed,
    bool AlertChannelEnabled,
    bool? FullScreenIntentAllowed,
    bool? ExactAlarmsAllowed,
    bool IgnoringBatteryOptimizations,
    int AlarmVolume,
    int AlarmVolumeMax,
    DndFilter Dnd,
    bool? PriorityModeAllowsAlarms,
    bool NotificationPolicyAccess,
    int AlarmVolumeLowestStep = 1,
    bool AlertChannelBlocked = false);

public enum ReadinessFix { Notifications, AlertChannel, FullScreenIntent, ExactAlarms, BatteryOptimization, AlarmVolume, DoNotDisturb, NotificationPolicyAccess }

public interface IAlarmReadiness
{
    Task<AlarmReadinessFacts> ReadAsync(CancellationToken cancellationToken);

    Task ApplyFixAsync(ReadinessFix fix, CancellationToken cancellationToken);
}

public sealed record BabyMonitorAlarmContent(Guid ProfileId, RingKind Kind, Guid? EpisodeId, string Title, string Body, int Slot);

public sealed record BabyMonitorProblemItem(Guid ProfileId, string ProfileName, LossKind Kind, bool Alerts);

public sealed record BabyMonitorProblemContent(IReadOnlyList<BabyMonitorProblemItem> Items, string Title, string Body);

public interface IBabyMonitorNotifier
{
    void ShowAlarm(BabyMonitorAlarmContent content, bool alert);

    void CancelAlarm(Guid profileId, int slot);

    void ShowProblem(BabyMonitorProblemContent content, bool alert);

    void CancelProblem();

    void ShowInfo(string title, string body);

    void ShowStopNotice(string title, string body);

    void CancelStopNotices();

    void CancelAll();
}

public sealed record BabyMonitorRunningEntry(Guid ProfileId, string ProfileName, Guid? SessionId, int Slot);

public sealed record BabyMonitorHeardEntry(Guid ProfileId, Guid EpisodeId, int RingCount);

public interface IBabyMonitorLocalStore
{
    Task<Guid?> GetOwnerAsync();

    Task SetOwnerAsync(Guid owner);

    Task<BabyMonitorPhoneSettings> GetSettingsAsync();

    Task SetSettingsAsync(BabyMonitorPhoneSettings settings);

    Task<IReadOnlyList<Guid>> GetLastRunAsync();

    Task SetLastRunAsync(IReadOnlyList<Guid> profileIds);

    Task<IReadOnlyList<BabyMonitorRunningEntry>> GetRunningAsync();

    Task SetRunningAsync(IReadOnlyList<BabyMonitorRunningEntry> entries);

    Task<IReadOnlyList<BabyMonitorHeardEntry>> GetHeardAsync();

    Task SetHeardAsync(IReadOnlyList<BabyMonitorHeardEntry> entries);

    Task<bool> GetFirstStartNoticesSeenAsync();

    Task SetFirstStartNoticesSeenAsync();

    Task<int> GetAlertChannelVersionAsync();

    Task SetAlertChannelVersionAsync(int version);

    Task ClearAsync();
}

public interface IBabyMonitorAutoStop
{
    void AutoStopChanged(TimeOnly? autoStopAt);
}

public interface IBabyMonitorActivity
{
    bool HasLiveSessions { get; }

    event Action? LiveChanged;
}

public interface IAppVisibility
{
    bool IsVisible { get; }

    event Action<bool>? VisibilityChanged;
}
