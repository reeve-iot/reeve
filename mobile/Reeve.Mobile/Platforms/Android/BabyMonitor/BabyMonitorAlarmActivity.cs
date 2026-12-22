using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Infrastructure;

using Button = global::Android.Widget.Button;
using Color = global::Android.Graphics.Color;
using Orientation = global::Android.Widget.Orientation;

namespace Reeve.Mobile.Platforms.Android.BabyMonitor;

[Activity(
    Name = "dev.reeve_iot.mobile.BabyMonitorAlarmActivity",
    Exported = false,
    ExcludeFromRecents = true,
    LaunchMode = LaunchMode.SingleTask,
    TaskAffinity = "dev.reeve_iot.mobile.alarm",
    Theme = "@android:style/Theme.Material.NoActionBar")]
public sealed class BabyMonitorAlarmActivity : Activity
{
    private IBabyMonitorSessions? sessions;
    private Guid profileId;
    private int slot;
    private Guid? episodeId;
    private RingKind kind;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        ShowOverLockScreen();
        sessions = ServiceProviderAccessor.GetRequiredService<IBabyMonitorSessions>();

        if (!ServiceProviderAccessor.GetRequiredService<IBabyMonitorActivity>().HasLiveSessions)
        {
            Finish();
            return;
        }

        sessions.Changed += OnSessionsChanged;
        Build(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        Build(intent);
    }

    protected override void OnDestroy()
    {
        if (sessions is not null)
        {
            sessions.Changed -= OnSessionsChanged;
        }

        base.OnDestroy();
    }

    private void ShowOverLockScreen()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(27))
        {
            SetShowWhenLocked(true);
            SetTurnScreenOn(true);
            Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
        }
        else
        {
#pragma warning disable CA1422 // The window flags are the only way below API 27.
            Window?.AddFlags(WindowManagerFlags.ShowWhenLocked | WindowManagerFlags.TurnScreenOn | WindowManagerFlags.KeepScreenOn);
#pragma warning restore CA1422
        }
    }

    private void Build(Intent? intent)
    {
        Guid.TryParse(intent?.GetStringExtra(DeviceDeepLinkKeys.BabyMonitorProfileId), out profileId);
        slot = intent?.GetIntExtra(DeviceDeepLinkKeys.BabyMonitorSlot, 0) ?? 0;
        episodeId = Guid.TryParse(intent?.GetStringExtra(DeviceDeepLinkKeys.BabyMonitorEpisodeId), out var episode) ? episode : null;

        kind = (RingKind)(intent?.GetIntExtra(BabyMonitorAndroid.KindExtra, (int)RingKind.Episode) ?? (int)RingKind.Episode);

        var layout = new LinearLayout(this) { Orientation = Orientation.Vertical };
        layout.SetGravity(GravityFlags.Center);
        layout.SetBackgroundColor(Color.ParseColor("#0F1714"));
        var pad = (int)(24 * Resources!.DisplayMetrics!.Density);
        layout.SetPadding(pad, pad, pad, pad);

        layout.AddView(Label(intent?.GetStringExtra(BabyMonitorAndroid.TitleExtra) ?? "Baby monitor", 30, bold: true));
        layout.AddView(Label(intent?.GetStringExtra(BabyMonitorAndroid.BodyExtra) ?? string.Empty, 18, bold: false));
        layout.AddView(ActionButton("OK", () => Act(BabyMonitorNotificationAction.Acknowledge)));
        layout.AddView(ActionButton("Open Reeve", OpenReeve));
        SetContentView(layout);
        Refresh();
    }

    private TextView Label(string text, float size, bool bold)
    {
        var view = new TextView(this) { Text = text, Gravity = GravityFlags.Center, TextSize = size };
        view.SetTextColor(Color.White);
        if (bold)
        {
            view.SetTypeface(null, TypefaceStyle.Bold);
        }

        view.SetPadding(0, 0, 0, (int)(16 * Resources!.DisplayMetrics!.Density));
        return view;
    }

    private Button ActionButton(string text, Action onClick)
    {
        var button = new Button(this) { Text = text };
        button.LayoutParameters = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, (int)(72 * Resources!.DisplayMetrics!.Density));
        button.Click += (_, _) => onClick();
        return button;
    }

    private void Act(BabyMonitorNotificationAction action)
    {
        var target = sessions;
        var (profile, notificationSlot, episode) = (profileId, slot, episodeId);
        if (target is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await target.HandleNotificationActionAsync(profile, notificationSlot, action, episode).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    BabyMonitorAndroid.Log($"alarm screen action failed: {ex.GetType().Name}");
                }
            });
        }

        Finish();
    }

    private void OpenReeve()
    {
        StartActivity(BabyMonitorAndroid.OpenMonitorIntent(this));
        Finish();
    }

    private void OnSessionsChanged() => RunOnUiThread(Refresh);

    private void Refresh()
    {
        var view = sessions?.Snapshot.FirstOrDefault(candidate => candidate.ProfileId == profileId);
        if (view?.Ring != kind)
        {
            Finish();
        }
    }
}
