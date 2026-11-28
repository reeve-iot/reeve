using Android.App;
using Android.Content;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Platforms.Android.BabyMonitor;

[BroadcastReceiver(Name = "dev.reeve_iot.mobile.BabyMonitorActionReceiver", Exported = false)]
public sealed class BabyMonitorActionReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (!Guid.TryParse(intent?.GetStringExtra(DeviceDeepLinkKeys.BabyMonitorProfileId), out var profileId))
        {
            return;
        }

        var action = BabyMonitorNotificationActions.Parse(intent?.GetStringExtra(DeviceDeepLinkKeys.BabyMonitorAction));

        var slot = intent!.GetIntExtra(DeviceDeepLinkKeys.BabyMonitorSlot, 0);
        Guid? episodeId = Guid.TryParse(intent.GetStringExtra(DeviceDeepLinkKeys.BabyMonitorEpisodeId), out var episode) ? episode : null;
        BabyMonitorReceiverWork.Run(GoAsync(), "notification action", sessions => sessions.HandleNotificationActionAsync(profileId, slot, action, episodeId));
    }
}
