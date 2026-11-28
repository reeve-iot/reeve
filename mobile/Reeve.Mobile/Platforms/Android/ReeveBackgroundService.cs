using Android.App;
using Android.Content;
using Android.OS;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Platforms.Android;

[Service(
    Name = "dev.reeve_iot.mobile.ReeveBackgroundService",
    Exported = false,
    ForegroundServiceType = global::Android.Content.PM.ForegroundService.TypeLocation
        | global::Android.Content.PM.ForegroundService.TypeSpecialUse)]
public sealed class ReeveBackgroundService : Service
{
    private const string ChannelId = "reeve.background";
    private const string JobsExtra = "reeve.background.jobs";
    private const int NotificationId = 4201;

    private const string OwesForegroundExtra = "reeve.background.owes-foreground";

    private static volatile int runningJobs;

    private bool foreground;

    public static BackgroundJobs Running => (BackgroundJobs)runningJobs;

    public static void Apply(Context context, BackgroundJobs jobs)
    {
        var intent = new Intent(context, typeof(ReeveBackgroundService));
        intent.PutExtra(JobsExtra, (int)jobs);
        if (jobs == BackgroundJobs.None)
        {
            try
            {
                context.StartService(intent);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("ReeveBackgroundService", $"stop not delivered: {ex.Message}");
            }

            return;
        }

        if (Running != BackgroundJobs.None)
        {
            context.StartService(intent);
            return;
        }

        intent.PutExtra(OwesForegroundExtra, true);
        context.StartForegroundService(intent);
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var jobs = (BackgroundJobs)(intent?.GetIntExtra(JobsExtra, 0) ?? 0);
        var owesForeground = intent?.GetBooleanExtra(OwesForegroundExtra, false) ?? false;

        if (jobs.HasFlag(BackgroundJobs.Location) && !HasLocationPermission())
        {
            jobs &= ~BackgroundJobs.Location;
        }

        if (jobs == BackgroundJobs.None)
        {
            Shutdown(startId, owesForeground);
            return StartCommandResult.NotSticky;
        }

        EnsureChannel();
        try
        {
            ServiceCompat.StartForeground(this, NotificationId, BuildNotification(jobs), TypesFor(jobs));
            foreground = true;
            runningJobs = (int)jobs;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("ReeveBackgroundService", $"StartForeground refused for {jobs}: {ex.Message}");
            Shutdown(startId, owesForeground);
        }

        return StartCommandResult.NotSticky;
    }

    public override void OnDestroy()
    {
        runningJobs = (int)BackgroundJobs.None;
        base.OnDestroy();
    }

    private void Shutdown(int startId, bool owesForeground)
    {
        if (owesForeground && !foreground)
        {
            try
            {
                EnsureChannel();
                ServiceCompat.StartForeground(this, NotificationId, BuildNotification(BackgroundJobs.Delivery),
                    TypesFor(BackgroundJobs.Delivery));
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("ReeveBackgroundService", $"contract StartForeground refused: {ex.Message}");
            }
        }

        ServiceCompat.StopForeground(this, ServiceCompat.StopForegroundRemove);
        foreground = false;
        runningJobs = (int)BackgroundJobs.None;

        StopSelf(startId);
    }

    private static int TypesFor(BackgroundJobs jobs)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            return 0;
        }

        var types = 0;
        if (jobs.HasFlag(BackgroundJobs.Location))
        {
            types |= (int)global::Android.Content.PM.ForegroundService.TypeLocation;
        }

        if ((jobs.HasFlag(BackgroundJobs.Delivery) || jobs.HasFlag(BackgroundJobs.BabyMonitor)) && OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            types |= (int)global::Android.Content.PM.ForegroundService.TypeSpecialUse;
        }

        return types;
    }

    private bool HasLocationPermission()
        => ContextCompat.CheckSelfPermission(this, global::Android.Manifest.Permission.AccessFineLocation)
               == global::Android.Content.PM.Permission.Granted
           || ContextCompat.CheckSelfPermission(this, global::Android.Manifest.Permission.AccessCoarseLocation)
               == global::Android.Content.PM.Permission.Granted;

    private void EnsureChannel()
    {
        var manager = (NotificationManager?)GetSystemService(NotificationService);
        if (manager is null)
        {
            return;
        }

        var channel = new NotificationChannel(ChannelId, "Background activity", NotificationImportance.Low)
        {
            Description = "Shown while Reeve shares this phone's location, runs the baby monitor or stays reachable with the app closed.",
        };
        channel.SetShowBadge(false);
        manager.CreateNotificationChannel(channel);
    }

    private Notification BuildNotification(BackgroundJobs jobs)
    {
        var notice = BackgroundServiceNotice.For(jobs);

        var builder = new NotificationCompat.Builder(this, ChannelId);
        builder.SetContentTitle(notice.Title);
        builder.SetContentText(notice.Text);
        builder.SetSmallIcon(Resource.Mipmap.appicon);
        builder.SetOngoing(true);
        builder.SetShowWhen(false);
        builder.SetOnlyAlertOnce(true);
        builder.SetPriority((int)NotificationPriority.Low);
        builder.SetCategory(NotificationCompat.CategoryService);
        return builder.Build() ?? throw new InvalidOperationException("NotificationCompat built no notification.");
    }
}
