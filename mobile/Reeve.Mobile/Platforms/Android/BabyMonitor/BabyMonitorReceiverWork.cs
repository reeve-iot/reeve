using Android.Content;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Platforms.Android.BabyMonitor;

internal static class BabyMonitorReceiverWork
{
    private static readonly TimeSpan Budget = BabyMonitorRuntime.NetworkTailBudget + TimeSpan.FromSeconds(2);

    public static void Run(BroadcastReceiver.PendingResult? pending, string what, Func<IBabyMonitorSessions, Task> work)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var task = work(ServiceProviderAccessor.GetRequiredService<IBabyMonitorSessions>());
                var finished = await Task.WhenAny(task, Task.Delay(Budget)).ConfigureAwait(false);
                if (finished == task)
                {
                    await task.ConfigureAwait(false);
                }
                else
                {
                    BabyMonitorAndroid.Log($"{what} did not finish in time");
                }
            }
            catch (Exception ex)
            {
                BabyMonitorAndroid.Log($"{what} failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                try
                {
                    pending?.Finish();
                }
                catch (Exception ex)
                {
                    BabyMonitorAndroid.Log($"{what} could not finish the broadcast: {ex.GetType().Name}");
                }
            }
        });
    }
}
