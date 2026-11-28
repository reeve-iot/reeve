using Android.App;
using Android.Content;

namespace Reeve.Mobile.Platforms.Android.BabyMonitor;

[BroadcastReceiver(Name = "dev.reeve_iot.mobile.BabyMonitorPackageReplacedReceiver", Exported = false, Enabled = true)]
[IntentFilter([Intent.ActionMyPackageReplaced])]
public sealed class BabyMonitorPackageReplacedReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent?.Action != Intent.ActionMyPackageReplaced)
        {
            return;
        }

        BabyMonitorReceiverWork.Run(GoAsync(), "package replaced", sessions => sessions.OnPackageReplacedAsync());
    }
}
