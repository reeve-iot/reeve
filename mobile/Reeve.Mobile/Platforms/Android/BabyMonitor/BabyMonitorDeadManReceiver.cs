using Android.App;
using Android.Content;

namespace Reeve.Mobile.Platforms.Android.BabyMonitor;

[BroadcastReceiver(Name = "dev.reeve_iot.mobile.BabyMonitorDeadManReceiver", Exported = false)]
public sealed class BabyMonitorDeadManReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
        => BabyMonitorReceiverWork.Run(GoAsync(), "dead-man", sessions => sessions.OnDeadManFiredAsync());
}
