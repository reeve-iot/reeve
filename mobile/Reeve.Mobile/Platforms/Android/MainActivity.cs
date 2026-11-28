using Android.App;
using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using AndroidX.Core.View;
using Microsoft.Maui.Controls;
using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile;

[MetaData("android.app.shortcuts", Resource = "@xml/shortcuts")]
[Activity(Name = "dev.reeve_iot.mobile.MainActivity", Theme = "@style/Maui.SplashTheme", MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Platforms.Android.ThreadConsentCoordinator.Lifetime.ActivityCreated(this, savedInstanceState is not null);

        ConfigureEdgeToEdge();

        HandleIntent(Intent, activityRestored: savedInstanceState is not null);
    }

    private void ConfigureEdgeToEdge()
    {
        var window = Window;
        if (window is null)
        {
            return;
        }

        WindowCompat.SetDecorFitsSystemWindows(window, false);
        if (!OperatingSystem.IsAndroidVersionAtLeast(35))
        {
            window.SetStatusBarColor(Android.Graphics.Color.Transparent);
            window.SetNavigationBarColor(Android.Graphics.Color.Transparent);
        }

        var decorView = window.DecorView;

        var isLightTheme = (Resources?.Configuration?.UiMode & UiMode.NightMask) != UiMode.NightYes;
        if (WindowCompat.GetInsetsController(window, decorView) is not { } controller)
        {
            return;
        }

        controller.AppearanceLightStatusBars = isLightTheme;
        controller.AppearanceLightNavigationBars = isLightTheme;
    }

    protected override void OnDestroy()
    {
        Platforms.Android.ThreadConsentCoordinator.Lifetime.ActivityDestroyed(this, IsFinishing && !IsChangingConfigurations);
        base.OnDestroy();
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Android.Content.Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (!Platforms.Android.CommissioningCoordinator.TrySettleFromActivityResult(requestCode, resultCode))
        {
            Platforms.Android.ThreadConsentCoordinator.TryComplete(requestCode, resultCode, data);
        }
    }

    protected override void OnNewIntent(Android.Content.Intent? intent)
    {
        base.OnNewIntent(intent);
        HandleIntent(intent, activityRestored: false);
    }

    private void HandleIntent(Android.Content.Intent? intent, bool activityRestored)
    {
        if (intent is null)
        {
            return;
        }

        var delivery = ExternalOpenRequests.Classify(
            activityRestored,
            launchedFromHistory: intent.Flags.HasFlag(Android.Content.ActivityFlags.LaunchedFromHistory));
        var (navigate, description) = ReadRequest(intent);
        var requests = Reeve.Mobile.Infrastructure.ServiceProviderAccessor.GetRequiredService<ExternalOpenRequests>();
        var ticket = requests.Admit(delivery, carriesRequest: navigate is not null);
        if (navigate is null)
        {
            return;
        }

        if (ticket is null)
        {
            System.Diagnostics.Debug.WriteLine($"Ignoring replayed intent for {description} ({delivery}).");
            return;
        }

        DispatchWhenHostReady(ticket, navigate, description);
    }

    private static (Func<Reeve.Mobile.Core.Abstractions.IAppNavigator, Task>? Navigate, string Description) ReadRequest(
        Android.Content.Intent intent)
    {
        var deviceIdString = intent.GetStringExtra(DeviceDeepLinkKeys.DeviceId);
        if (Guid.TryParse(deviceIdString, out var deviceId))
        {
            const int NoChannel = int.MinValue;
            var rawChannelIndex = intent.GetIntExtra(DeviceDeepLinkKeys.ChannelIndex, NoChannel);
            int? channelIndex = rawChannelIndex == NoChannel ? null : rawChannelIndex;

            return (navigator => navigator.GoToDeviceAsync(deviceId, channelIndex),
                $"device {deviceId} (gang {channelIndex?.ToString() ?? "none"})");
        }

        var settingsTarget = intent.GetStringExtra(DeviceDeepLinkKeys.SettingsTarget);
        if (!string.IsNullOrWhiteSpace(settingsTarget))
        {
            return (navigator => navigator.GoToSettingsAsync(settingsTarget), $"settings target '{settingsTarget}'");
        }

        var onboardingTarget = intent.GetStringExtra(DeviceDeepLinkKeys.OnboardingTarget);
        if (!string.IsNullOrWhiteSpace(onboardingTarget))
        {
            return (navigator => navigator.GoToOnboardingAsync(), $"onboarding target '{onboardingTarget}'");
        }

        if (!string.IsNullOrWhiteSpace(intent.GetStringExtra(DeviceDeepLinkKeys.BabyMonitorTarget)))
        {
            return (navigator => navigator.GoToBabyMonitorAsync(), "baby monitor");
        }

        return (null, string.Empty);
    }

    private static void DispatchWhenHostReady(
        OpenRequestTicket ticket,
        Func<Reeve.Mobile.Core.Abstractions.IAppNavigator, Task> navigate,
        string description)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var ready = ShellHostPage.Current is { } host
                    && await ticket.WaitForHostAsync(
                        Task.WhenAll(host.HostReady, host.WhenOpenAsync()),
                        token => WhenActivatedAsync(host.Window, token));
                if (!ready)
                {
                    System.Diagnostics.Debug.WriteLine($"Dropped a stale intent for {description}.");
                    return;
                }

                var navigator = Reeve.Mobile.Infrastructure.ServiceProviderAccessor
                    .GetRequiredService<Reeve.Mobile.Infrastructure.HostNavigator>()
                    .Guarded(() => ConsumeOnScreen(ticket, description));
                await navigate(navigator);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error handling intent for {description}: {ex}");
            }
        });
    }

    private static bool ConsumeOnScreen(OpenRequestTicket ticket, string description)
    {
        var open = ticket.TryConsume(HostOnScreen());
        if (!open)
        {
            System.Diagnostics.Debug.WriteLine($"Dropped a stale, superseded or off-screen intent for {description}.");
        }

        return open;
    }

    private static bool HostOnScreen() => ShellHostPage.Current?.Window?.IsActivated == true;

    private static async Task WhenActivatedAsync(Microsoft.Maui.Controls.Window? window, CancellationToken token)
    {
        if (window is null || window.IsActivated)
        {
            return;
        }

        var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnActivated(object? sender, EventArgs e) => activated.TrySetResult();
        window.Activated += OnActivated;
        try
        {
            if (!window.IsActivated)
            {
                await activated.Task.WaitAsync(token);
            }
        }
        finally
        {
            window.Activated -= OnActivated;
        }
    }
}
