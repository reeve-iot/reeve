using Android.App;
using Android.Content;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Platforms.Android.BabyMonitor;

public sealed class AndroidDeadManSwitch(Context context, Action<string> log) : IDeadManSwitch
{
    private const int RequestCode = 6001;
    private const int ShowRequestCode = 6002;

    public void Arm(DateTimeOffset fireAtUtc)
    {
        try
        {
            var alarms = (AlarmManager?)context.GetSystemService(Context.AlarmService);
            if (alarms is null)
            {
                return;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(31) && !alarms.CanScheduleExactAlarms())
            {
                log("dead-man not armed: exact alarms are not allowed");
                return;
            }

            alarms.SetAlarmClock(
                new AlarmManager.AlarmClockInfo(fireAtUtc.ToUnixTimeMilliseconds(), BabyMonitorAndroid.OpenMonitor(context, ShowRequestCode)),
                Operation());
        }
        catch (Exception ex)
        {
            log($"dead-man not armed: {ex.GetType().Name}");
        }
    }

    public void Disarm()
    {
        try
        {
            ((AlarmManager?)context.GetSystemService(Context.AlarmService))?.Cancel(Operation());
        }
        catch (Exception ex)
        {
            log($"dead-man not disarmed: {ex.GetType().Name}");
        }
    }

    private PendingIntent Operation()
        => PendingIntent.GetBroadcast(
               context, RequestCode, new Intent(context, typeof(BabyMonitorDeadManReceiver)),
               PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)
           ?? throw new InvalidOperationException("No PendingIntent for the dead-man switch.");
}
