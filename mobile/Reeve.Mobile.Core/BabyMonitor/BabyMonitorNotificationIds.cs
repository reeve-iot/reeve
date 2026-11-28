namespace Reeve.Mobile.Core.BabyMonitor;

public static class BabyMonitorNotificationIds
{
    public const int AlarmBase = 6100;
    public const int NoticeBase = 6200;
    public const int NoticeCount = 50;
    public const int Problem = 6300;
    public const int ReservedEnd = 6399;

    public static int Alarm(int slot) => AlarmBase + slot;

    public static int Notice(int counter) => NoticeBase + (int)((uint)counter % NoticeCount);

    public static bool IsBabyMonitor(int id) => id is >= AlarmBase and <= ReservedEnd;

    public static bool IsNotice(int id) => id is >= NoticeBase and < NoticeBase + NoticeCount;

    public static bool IsAlarm(int id) => id is >= AlarmBase and < NoticeBase;

    public static int ActionRequestCode(int slot, BabyMonitorNotificationAction action) => (slot * 10) + (int)action;

    public static string AlertChannelId(int version) => $"reeve.babymonitor.alert.v{Math.Max(1, version)}";

    public static bool AlertChannelNeedsReversion(bool policyAccessGranted, bool createdWithPolicyAccess, bool channelBypassesDnd)
        => policyAccessGranted && !createdWithPolicyAccess && !channelBypassesDnd;
}
