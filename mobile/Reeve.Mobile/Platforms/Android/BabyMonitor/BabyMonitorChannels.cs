using Android.App;
using Android.Content;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Platforms.Android.BabyMonitor;

internal static class BabyMonitorChannels
{
    public static int AlertVersion(IBabyMonitorLocalStore store) => store.GetAlertChannelVersionAsync().GetAwaiter().GetResult();

    public static string AccessKey(string channelId) => $"alertChannel.createdWithPolicyAccess.{channelId}";

    public static string EnsureAlert(NotificationManager manager, IBabyMonitorLocalStore store)
    {
        var id = BabyMonitorNotificationIds.AlertChannelId(AlertVersion(store));
        if (manager.GetNotificationChannel(id) is not null)
        {
            return id;
        }

        var channel = new NotificationChannel(id, "Baby monitor alarm", NotificationImportance.High)
        {
            Description = "Rings when the baby monitor detects crying or movement, or has not been working for a while.",
            LockscreenVisibility = NotificationVisibility.Public,
        };
        channel.SetSound(null, null);
        channel.EnableVibration(false);
        channel.SetShowBadge(false);
        channel.SetBypassDnd(true);
        manager.CreateNotificationChannel(channel);
        Preferences.Default.Set(AccessKey(id), manager.IsNotificationPolicyAccessGranted, BabyMonitorAndroid.PreferencesShare);
        return id;
    }

    public static void EnsureQuiet(NotificationManager manager)
    {
        if (manager.GetNotificationChannel(BabyMonitorAndroid.StatusChannelId) is null)
        {
            manager.CreateNotificationChannel(new NotificationChannel(BabyMonitorAndroid.StatusChannelId, "Baby monitor problems", NotificationImportance.Default)
            {
                Description = "One notification when the baby monitor cannot vouch for itself. Follows silent mode and Do Not Disturb.",
            });
        }

        if (manager.GetNotificationChannel(BabyMonitorAndroid.NoticeChannelId) is null)
        {
            manager.CreateNotificationChannel(new NotificationChannel(BabyMonitorAndroid.NoticeChannelId, "Baby monitor notices", NotificationImportance.Default)
            {
                Description = "Short notices: nobody has answered yet, the monitor stopped, motion reported for a long time.",
            });
        }
    }
}
