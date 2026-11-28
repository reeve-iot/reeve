using Android.App;
using Android.Content;

namespace Reeve.Mobile.Platforms.Android.BabyMonitor;

[BroadcastReceiver(Name = "dev.reeve_iot.mobile.BabyMonitorBootReceiver", Exported = true, Enabled = true)]
[IntentFilter([Intent.ActionBootCompleted])]
public sealed class BabyMonitorBootReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent?.Action != Intent.ActionBootCompleted)
        {
            return;
        }

        BabyMonitorReceiverWork.Run(GoAsync(), "boot", sessions => sessions.OnBootCompletedAsync());
    }
}
