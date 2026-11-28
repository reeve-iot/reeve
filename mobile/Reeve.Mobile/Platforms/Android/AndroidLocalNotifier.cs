using Android.App;
using Android.Content;
using AndroidX.Core.App;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Platforms.Android;

public sealed class AndroidLocalNotifier : ILocalNotifier
{
    private const string LowChannelId = "reeve.automations.low";
    private const string DefaultChannelId = "reeve.automations.default";
    private const string HighChannelId = "reeve.automations.high";

    private static int nextNotificationId = 5000;

    public void Show(string title, string message, LocalNotificationImportance importance)
    {
        var context = global::Android.App.Application.Context;
        if (context is null)
        {
            return;
        }

        var channelId = EnsureChannel(context, importance);

        var builder = new NotificationCompat.Builder(context, channelId);
        builder.SetContentTitle(title);
        builder.SetContentText(message);
        builder.SetSmallIcon(Resource.Mipmap.appicon);
        builder.SetAutoCancel(true);
        builder.SetCategory(NotificationCompat.CategoryMessage);
        builder.SetStyle(new NotificationCompat.BigTextStyle().BigText(message));

        var packageName = context.PackageName;
        var launch = packageName is null ? null : context.PackageManager?.GetLaunchIntentForPackage(packageName);
        if (launch is not null)
        {
            launch.AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
            builder.SetContentIntent(PendingIntent.GetActivity(
                context, 0, launch, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent));
        }

        var notification = builder.Build();
        var manager = NotificationManagerCompat.From(context);
        if (notification is not null && manager is not null)
        {
            int id;
            do
            {
                id = Interlocked.Increment(ref nextNotificationId);
            }
            while (BabyMonitorNotificationIds.IsBabyMonitor(id));
            manager.Notify(id, notification);
        }
    }

    private static string EnsureChannel(Context context, LocalNotificationImportance importance)
    {
        var (id, name, level) = importance switch
        {
            LocalNotificationImportance.Low =>
                (LowChannelId, "Automations (quiet)", NotificationImportance.Low),
            LocalNotificationImportance.High =>
                (HighChannelId, "Automations (urgent)", NotificationImportance.High),
            _ => (DefaultChannelId, "Automations", NotificationImportance.Default),
        };

        var channel = new NotificationChannel(id, name, level)
        {
            Description = "Notifications your automations asked Reeve to send you.",
        };

        var manager = (NotificationManager?)context.GetSystemService(Context.NotificationService);
        manager?.CreateNotificationChannel(channel);
        return id;
    }
}
