using Android.App;
using Android.Content;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Platforms.Android.BabyMonitor;

internal static class BabyMonitorAndroid
{
    public const string PreferencesShare = "reeve.babymonitor";

    public const string StatusChannelId = "reeve.babymonitor.status";
    public const string NoticeChannelId = "reeve.babymonitor.notice";

    public const string KindExtra = "babyMonitorKind";
    public const string TitleExtra = "babyMonitorTitle";
    public const string BodyExtra = "babyMonitorBody";

    public static void Log(string message) => global::Android.Util.Log.Info("BabyMonitor", message);

    public static Intent OpenMonitorIntent(Context context)
    {
        var intent = new Intent(context, typeof(MainActivity));
        intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
        intent.PutExtra(DeviceDeepLinkKeys.BabyMonitorTarget, "open");
        return intent;
    }

    public static PendingIntent OpenMonitor(Context context, int requestCode)
        => PendingIntent.GetActivity(context, requestCode, OpenMonitorIntent(context), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)
           ?? throw new InvalidOperationException("No PendingIntent for the monitor screen.");

    public static void PutAlarmExtras(Intent intent, BabyMonitorAlarmContent content)
    {
        intent.PutExtra(DeviceDeepLinkKeys.BabyMonitorProfileId, content.ProfileId.ToString());
        intent.PutExtra(DeviceDeepLinkKeys.BabyMonitorSlot, content.Slot);
        if (content.EpisodeId is { } episode)
        {
            intent.PutExtra(DeviceDeepLinkKeys.BabyMonitorEpisodeId, episode.ToString());
        }

        intent.PutExtra(KindExtra, (int)content.Kind);
        intent.PutExtra(TitleExtra, content.Title);
        intent.PutExtra(BodyExtra, content.Body);
    }

    public static PendingIntent ActionBroadcast(Context context, BabyMonitorAlarmContent content, BabyMonitorNotificationAction action)
    {
        var intent = new Intent(context, typeof(BabyMonitorActionReceiver));
        intent.SetAction($"reeve.babymonitor.{action}");
        intent.PutExtra(DeviceDeepLinkKeys.BabyMonitorProfileId, content.ProfileId.ToString());
        intent.PutExtra(DeviceDeepLinkKeys.BabyMonitorSlot, content.Slot);
        intent.PutExtra(DeviceDeepLinkKeys.BabyMonitorAction, action.ToString());
        if (content.EpisodeId is { } episode)
        {
            intent.PutExtra(DeviceDeepLinkKeys.BabyMonitorEpisodeId, episode.ToString());
        }

        return PendingIntent.GetBroadcast(
                   context, BabyMonitorNotificationIds.ActionRequestCode(content.Slot, action), intent,
                   PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)
               ?? throw new InvalidOperationException("No PendingIntent for a notification action.");
    }

    public static PendingIntent AlarmScreen(Context context, BabyMonitorAlarmContent content)
    {
        var intent = new Intent(context, typeof(BabyMonitorAlarmActivity));
        intent.AddFlags(ActivityFlags.NewTask);
        PutAlarmExtras(intent, content);
        return PendingIntent.GetActivity(
                   context, BabyMonitorNotificationIds.Alarm(content.Slot), intent,
                   PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)
               ?? throw new InvalidOperationException("No PendingIntent for the alarm screen.");
    }
}
