using Android.App;
using Android.Content;
using Android.Media;
using Android.OS;
using Android.Provider;
using AndroidX.Core.App;
using Reeve.Mobile.Core.BabyMonitor;

using AndroidUri = global::Android.Net.Uri;
using Stream = global::Android.Media.Stream;

namespace Reeve.Mobile.Platforms.Android.BabyMonitor;

public sealed class AndroidAlarmReadiness(Context context, IBabyMonitorLocalStore store) : IAlarmReadiness
{
    public async Task<AlarmReadinessFacts> ReadAsync(CancellationToken cancellationToken)
    {
        var manager = (NotificationManager?)context.GetSystemService(Context.NotificationService);
        var alarms = (AlarmManager?)context.GetSystemService(Context.AlarmService);
        var power = (PowerManager?)context.GetSystemService(Context.PowerService);
        var audio = (AudioManager?)context.GetSystemService(Context.AudioService);

        var alertEnabled = true;
        var alertBlocked = false;
        var policyAccess = manager?.IsNotificationPolicyAccessGranted ?? false;
        if (manager is not null)
        {
            await ReverseAlertChannelIfNeededAsync(manager, policyAccess).ConfigureAwait(false);
            var channelId = BabyMonitorChannels.EnsureAlert(manager, store);

            var importance = manager.GetNotificationChannel(channelId)?.Importance;
            alertEnabled = importance >= NotificationImportance.High;
            alertBlocked = importance is null || importance == NotificationImportance.None;
        }

        var filter = manager?.CurrentInterruptionFilter ?? InterruptionFilter.Unknown;
        return new AlarmReadinessFacts(
            NotificationsAllowed: NotificationManagerCompat.From(context)?.AreNotificationsEnabled() ?? false,
            AlertChannelEnabled: alertEnabled,
            AlertChannelBlocked: alertBlocked,
            FullScreenIntentAllowed: OperatingSystem.IsAndroidVersionAtLeast(34) ? manager?.CanUseFullScreenIntent() : null,
            ExactAlarmsAllowed: OperatingSystem.IsAndroidVersionAtLeast(31) ? alarms?.CanScheduleExactAlarms() : null,
            IgnoringBatteryOptimizations: power?.IsIgnoringBatteryOptimizations(context.PackageName) ?? false,
            AlarmVolume: audio?.GetStreamVolume(Stream.Alarm) ?? 0,
            AlarmVolumeMax: audio?.GetStreamMaxVolume(Stream.Alarm) ?? 1,
            AlarmVolumeLowestStep: LowestStep(audio),
            Dnd: filter switch
            {
                InterruptionFilter.All => DndFilter.Off,
                InterruptionFilter.Priority => DndFilter.Priority,
                InterruptionFilter.Alarms => DndFilter.AlarmsOnly,
                InterruptionFilter.None => DndFilter.TotalSilence,
                _ => DndFilter.Unknown,
            },
            PriorityModeAllowsAlarms: filter == InterruptionFilter.Priority ? PriorityAllowsAlarms(manager) : null,
            NotificationPolicyAccess: policyAccess);
    }

    private static int LowestStep(AudioManager? audio)
        => OperatingSystem.IsAndroidVersionAtLeast(28) && audio is not null ? Math.Max(1, audio.GetStreamMinVolume(Stream.Alarm)) : 1;

    public Task ApplyFixAsync(ReadinessFix fix, CancellationToken cancellationToken)
    {
        if (fix == ReadinessFix.AlarmVolume)
        {
            ((AudioManager?)context.GetSystemService(Context.AudioService))?.AdjustStreamVolume(Stream.Alarm, Adjust.Raise, VolumeNotificationFlags.ShowUi);
            return Task.CompletedTask;
        }

        var intent = SettingsFor(fix);
        intent.AddFlags(ActivityFlags.NewTask);
        try
        {
            (Microsoft.Maui.ApplicationModel.Platform.CurrentActivity ?? context).StartActivity(intent);
        }
        catch (ActivityNotFoundException)
        {
            var details = new Intent(Settings.ActionApplicationDetailsSettings, AndroidUri.Parse($"package:{context.PackageName}"));
            details.AddFlags(ActivityFlags.NewTask);
            context.StartActivity(details);
        }

        return Task.CompletedTask;
    }

    private Intent SettingsFor(ReadinessFix fix)
    {
        var packageUri = AndroidUri.Parse($"package:{context.PackageName}");
        return fix switch
        {
            ReadinessFix.Notifications => new Intent(Settings.ActionAppNotificationSettings).PutExtra(Settings.ExtraAppPackage, context.PackageName),
            ReadinessFix.AlertChannel => new Intent(Settings.ActionChannelNotificationSettings)
                .PutExtra(Settings.ExtraAppPackage, context.PackageName)
                .PutExtra(Settings.ExtraChannelId, BabyMonitorNotificationIds.AlertChannelId(BabyMonitorChannels.AlertVersion(store))),
            ReadinessFix.FullScreenIntent when OperatingSystem.IsAndroidVersionAtLeast(34)
                => new Intent(Settings.ActionManageAppUseFullScreenIntent, packageUri),
            ReadinessFix.ExactAlarms when OperatingSystem.IsAndroidVersionAtLeast(31)
                => new Intent(Settings.ActionRequestScheduleExactAlarm, packageUri),
            ReadinessFix.BatteryOptimization => new Intent(Settings.ActionRequestIgnoreBatteryOptimizations, packageUri),
            ReadinessFix.DoNotDisturb => new Intent("android.settings.ZEN_MODE_SETTINGS"),
            ReadinessFix.NotificationPolicyAccess => new Intent(Settings.ActionNotificationPolicyAccessSettings),
            _ => new Intent(Settings.ActionApplicationDetailsSettings, packageUri),
        };
    }

    private async Task ReverseAlertChannelIfNeededAsync(NotificationManager manager, bool policyAccess)
    {
        var version = BabyMonitorChannels.AlertVersion(store);
        var id = BabyMonitorNotificationIds.AlertChannelId(version);
        if (manager.GetNotificationChannel(id) is not { } channel)
        {
            return;
        }

        if ((manager.GetActiveNotifications() ?? []).Any(active => BabyMonitorNotificationIds.IsAlarm(active.Id)))
        {
            return;
        }

        var createdWithAccess = Preferences.Default.Get(BabyMonitorChannels.AccessKey(id), false, BabyMonitorAndroid.PreferencesShare);
        if (BabyMonitorNotificationIds.AlertChannelNeedsReversion(policyAccess, createdWithAccess, channel.CanBypassDnd()))
        {
            manager.DeleteNotificationChannel(id);
            await store.SetAlertChannelVersionAsync(Math.Max(1, version) + 1).ConfigureAwait(false);
        }
    }

    private static bool? PriorityAllowsAlarms(NotificationManager? manager)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(28))
        {
            return true;
        }

        var policy = manager?.NotificationPolicy;
        return policy is null ? null : policy.PriorityCategories.HasFlag(NotificationPriorityCategory.Alarms);
    }
}
