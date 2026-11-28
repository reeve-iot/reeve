using Reeve.Mobile.Converters;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile;

using Application = Microsoft.Maui.Controls.Application;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();

        var settingsService = ServiceProviderAccessor.GetRequiredService<ISettingsService>();
        UserAppTheme = AppThemeMapping.ToAppTheme(settingsService.GetThemeAsync().GetAwaiter().GetResult());

        RequestedThemeChanged += (_, _) => TileTokens.InvalidateCache();
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var host = ServiceProviderAccessor.GetRequiredService<ShellHostPage>();

        var sharing = ServiceProviderAccessor.GetRequiredService<ILocationSharingController>();
        _ = sharing.ApplyAsync(CancellationToken.None);

        return new Window(host);
    }

    protected override void OnStart()
    {
        base.OnStart();
        var lifecycleManager = ServiceProviderAccessor.GetRequiredService<AppLifecycleManager>();
        _ = lifecycleManager.OnResumeAsync();

        StartNotifications();

        _ = ServiceProviderAccessor.GetRequiredService<IBabyMonitorSessions>().ReconcileOrphansAsync();
    }

    private static void StartNotifications()
    {
        var notifications = ServiceProviderAccessor.GetRequiredService<AutomationNotificationPresenter>();
        _ = notifications.StartAsync();

        var delivery = ServiceProviderAccessor.GetRequiredService<IBackgroundDeliveryController>();
        _ = delivery.ApplyAsync(CancellationToken.None);
    }

    protected override void OnSleep()
    {
        base.OnSleep();

        ServiceProviderAccessor.GetRequiredService<BiometricResumeLock>().Backgrounded();

        var lifecycleManager = ServiceProviderAccessor.GetRequiredService<AppLifecycleManager>();
        _ = lifecycleManager.OnSuspendAsync();
    }

    protected override void OnResume()
    {
        base.OnResume();

        if (ServiceProviderAccessor.GetRequiredService<BiometricResumeLock>().ConsumeResumeIsDue())
        {
            ShellHostPage.Current?.RelockAfterBackground();
        }

        var sharing = ServiceProviderAccessor.GetRequiredService<ILocationSharingController>();
        _ = sharing.ApplyAsync(CancellationToken.None);

        var lifecycleManager = ServiceProviderAccessor.GetRequiredService<AppLifecycleManager>();
        _ = lifecycleManager.OnResumeAsync();

        StartNotifications();
    }
}
