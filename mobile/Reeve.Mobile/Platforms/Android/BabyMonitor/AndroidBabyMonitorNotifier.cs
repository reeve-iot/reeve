using Android.App;
using Android.Content;
using Android.OS;
using AndroidX.Core.App;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Platforms.Android.BabyMonitor;

public sealed class AndroidBabyMonitorNotifier(Context context, IBabyMonitorLocalStore store) : IBabyMonitorNotifier
{
    private const string StopNoticeExtra = "reeve.babymonitor.stop_notice";

    private static int noticeCounter;

    private NotificationManager? Manager => (NotificationManager?)context.GetSystemService(Context.NotificationService);

    public void ShowAlarm(BabyMonitorAlarmContent content, bool alert)
    {
        if (Manager is not { } manager)
        {
            return;
        }

        var id = BabyMonitorNotificationIds.Alarm(content.Slot);

        if (alert && IsShowing(manager, id))
        {
            manager.Cancel(id);
        }

        var builder = new NotificationCompat.Builder(context, BabyMonitorChannels.EnsureAlert(manager, store));
        builder.SetSmallIcon(Resource.Mipmap.appicon);
        builder.SetContentTitle(content.Title);
        SetBody(builder, content.Body);
        builder.SetCategory(NotificationCompat.CategoryAlarm);
        builder.SetPriority(NotificationCompat.PriorityMax);
        builder.SetVisibility(NotificationCompat.VisibilityPublic);
        builder.SetOngoing(true);
        builder.SetAutoCancel(false);
        builder.SetOnlyAlertOnce(!alert);
        builder.SetSilent(!alert);
        builder.SetContentIntent(BabyMonitorAndroid.OpenMonitor(context, BabyMonitorNotificationIds.Alarm(content.Slot)));
        builder.AddAction(0, "OK", BabyMonitorAndroid.ActionBroadcast(context, content, BabyMonitorNotificationAction.Acknowledge));
        if (alert && (!OperatingSystem.IsAndroidVersionAtLeast(34) || manager.CanUseFullScreenIntent()))
        {
            builder.SetFullScreenIntent(BabyMonitorAndroid.AlarmScreen(context, content), true);
        }

        Post(id, builder);
    }

    public void CancelAlarm(Guid profileId, int slot) => Manager?.Cancel(BabyMonitorNotificationIds.Alarm(slot));

    public void ShowProblem(BabyMonitorProblemContent content, bool alert)
    {
        if (Manager is not { } manager)
        {
            return;
        }

        BabyMonitorChannels.EnsureQuiet(manager);
        var builder = new NotificationCompat.Builder(context, BabyMonitorAndroid.StatusChannelId);
        builder.SetSmallIcon(Resource.Mipmap.appicon);
        builder.SetContentTitle(content.Title);
        SetBody(builder, content.Body);
        builder.SetCategory(NotificationCompat.CategoryStatus);
        builder.SetPriority(NotificationCompat.PriorityDefault);
        builder.SetVisibility(NotificationCompat.VisibilityPublic);
        builder.SetOnlyAlertOnce(true);

        builder.SetAutoCancel(false);
        builder.SetSilent(!alert);
        builder.SetContentIntent(BabyMonitorAndroid.OpenMonitor(context, BabyMonitorNotificationIds.Problem));
        Post(BabyMonitorNotificationIds.Problem, builder);
    }

    public void CancelProblem() => Manager?.Cancel(BabyMonitorNotificationIds.Problem);

    public void ShowInfo(string title, string body) => PostNotice(title, body, stopNotice: false);

    public void ShowStopNotice(string title, string body) => PostNotice(title, body, stopNotice: true);

    public void CancelStopNotices()
    {
        if (Manager is not { } manager)
        {
            return;
        }

        foreach (var active in manager.GetActiveNotifications() ?? [])
        {
            if (BabyMonitorNotificationIds.IsNotice(active.Id) && active.Notification?.Extras?.GetBoolean(StopNoticeExtra) == true)
            {
                manager.Cancel(active.Id);
            }
        }
    }

    private void PostNotice(string title, string body, bool stopNotice)
    {
        if (Manager is not { } manager)
        {
            return;
        }

        BabyMonitorChannels.EnsureQuiet(manager);
        var id = NextNoticeId(manager);
        var builder = new NotificationCompat.Builder(context, BabyMonitorAndroid.NoticeChannelId);
        builder.SetSmallIcon(Resource.Mipmap.appicon);
        builder.SetContentTitle(title);
        SetBody(builder, body);
        builder.SetCategory(NotificationCompat.CategoryMessage);
        builder.SetAutoCancel(true);
        if (stopNotice)
        {
            var extras = new Bundle();
            extras.PutBoolean(StopNoticeExtra, true);
            builder.AddExtras(extras);
        }

        builder.SetContentIntent(BabyMonitorAndroid.OpenMonitor(context, id));
        Post(id, builder);
    }

    public void CancelAll()
    {
        if (Manager is not { } manager)
        {
            return;
        }

        foreach (var active in manager.GetActiveNotifications() ?? [])
        {
            if (BabyMonitorNotificationIds.IsBabyMonitor(active.Id))
            {
                manager.Cancel(active.Id);
            }
        }
    }

    private static int NextNoticeId(NotificationManager manager)
    {
        var showing = (manager.GetActiveNotifications() ?? []).Select(active => active.Id).ToHashSet();
        var id = 0;
        for (var tried = 0; tried < BabyMonitorNotificationIds.NoticeCount; tried++)
        {
            id = BabyMonitorNotificationIds.Notice(Interlocked.Increment(ref noticeCounter));
            if (!showing.Contains(id))
            {
                break;
            }
        }

        return id;
    }

    private static bool IsShowing(NotificationManager manager, int id)
        => (manager.GetActiveNotifications() ?? []).Any(active => active.Id == id);

    private static void SetBody(NotificationCompat.Builder builder, string body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return;
        }

        builder.SetContentText(body);
        builder.SetStyle(new NotificationCompat.BigTextStyle().BigText(body));
    }

    private void Post(int id, NotificationCompat.Builder builder)
    {
        var notification = builder.Build();
        if (notification is not null)
        {
            NotificationManagerCompat.From(context)?.Notify(id, notification);
        }
    }
}
