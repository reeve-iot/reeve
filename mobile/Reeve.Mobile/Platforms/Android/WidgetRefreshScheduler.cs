using Android.Content;
using AndroidX.Work;
using Java.Util.Concurrent;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Platforms.Android;

public sealed class WidgetRefreshScheduler : IWidgetRefreshScheduler
{
    internal const string UniqueWorkName = "reeve-widget-refresh";

    private readonly Context context;
    private readonly Action<string> log;

    public WidgetRefreshScheduler(Context? context = null, Action<string>? log = null)
    {
        this.context = context ?? global::Android.App.Application.Context;
        this.log = log ?? (message => System.Diagnostics.Debug.WriteLine($"WidgetRefreshScheduler: {message}"));
    }

    public Task ScheduleAsync()
    {
        try
        {
            var request = (PeriodicWorkRequest)new PeriodicWorkRequest.Builder(
                    Java.Lang.Class.FromType(typeof(ReeveWidgetRefreshWorker)),
                    (long)WidgetRefresh.WidgetRefreshInterval.TotalMilliseconds,
                    TimeUnit.Milliseconds!)
                .AddTag(UniqueWorkName)
                .Build();

            WorkManager.GetInstance(context)
                .EnqueueUniquePeriodicWork(UniqueWorkName, ExistingPeriodicWorkPolicy.Update!, request);

            log($"periodic widget refresh armed at {WidgetRefresh.WidgetRefreshInterval}.");
        }
        catch (Exception ex)
        {
            log($"could not arm the periodic widget refresh — {ex.GetType().Name}: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    public Task CancelAsync()
    {
        try
        {
            WorkManager.GetInstance(context).CancelUniqueWork(UniqueWorkName);
            log("periodic widget refresh cancelled.");
        }
        catch (Exception ex)
        {
            log($"could not cancel the periodic widget refresh — {ex.GetType().Name}: {ex.Message}");
        }

        return Task.CompletedTask;
    }
}
