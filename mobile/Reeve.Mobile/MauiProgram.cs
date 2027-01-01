using CommunityToolkit.Maui;
using Microsoft.Extensions.Logging;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Scenes;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.ActionFlows;
using Reeve.Mobile.Core.Services.Ecosystems;
using Reeve.Mobile.Core.Services.Onboarding;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.ViewModels.BabyMonitor;
using Reeve.Mobile.Infrastructure;
using Reeve.Mobile.Pages;
using BabyMonitorHead = Reeve.Mobile.Platforms.Android.BabyMonitor;

namespace Reeve.Mobile;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseMauiCommunityToolkit()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            })
            .ConfigureMauiHandlers(handlers => handlers
                .AddHandler<Reeve.Mobile.Controls.ClaimingWebView, Reeve.Mobile.Platforms.Android.ClaimingWebViewHandler>()
                .AddHandler<Reeve.Mobile.Controls.LevelSlider, Reeve.Mobile.Platforms.Android.LevelSliderHandler>());

        builder.Logging.AddProvider(new Reeve.Mobile.Platforms.Android.LogcatLoggerProvider());
        builder.Logging.AddFilter<Reeve.Mobile.Platforms.Android.LogcatLoggerProvider>((category, level) =>
            level >= LogLevel.Information && category?.StartsWith("Reeve.", StringComparison.Ordinal) == true);

        Microsoft.Maui.Handlers.WebViewHandler.Mapper.AppendToMapping(
            "ReeveAutoplay",
            (handler, _) => handler.PlatformView.Settings.MediaPlaybackRequiresUserGesture = false);

#if DEBUG
        global::Android.Webkit.WebView.SetWebContentsDebuggingEnabled(true);
#endif

        builder.Services.AddSingleton<ISecureTokenStorage, MauiSecureTokenStorage>();

        builder.Services.AddSingleton<ICookieSessionStore, CookieSessionStore>();

        builder.Services.AddSingleton(provider =>
        {
            var cookieStore = provider.GetRequiredService<ICookieSessionStore>();
            return new HttpClient(ApiHttpHandlerFactory.Create(cookieStore.Container)) { Timeout = ApiTiming.ClientTimeout };
        });

        builder.Services.AddSingleton<IAuthApiClient, AuthApiClient>();

        builder.Services.AddSingleton<ChallengeBinding>();
        builder.Services.AddSingleton<SessionService>();
        builder.Services.AddSingleton<ISessionService>(provider => provider.GetRequiredService<SessionService>());
        builder.Services.AddSingleton<ISessionManager>(provider => provider.GetRequiredService<SessionService>());
        builder.Services.AddSingleton<IReeveApiClient, ReeveApiClient>();

        builder.Services.AddSingleton<ITwoFactorApiClient, TwoFactorApiClient>();

        builder.Services.AddSingleton<ITwoFactorEnrollmentState, TwoFactorEnrollmentState>();

        builder.Services.AddSingleton<IPasskeyRecoveryCodeState, PasskeyRecoveryCodeState>();

        builder.Services.AddSingleton<ISystemClipboard, AndroidSystemClipboard>();

        builder.Services.AddSingleton<IOnboardingApiClient, OnboardingApiClient>();
        builder.Services.AddSingleton<IOnboardingHandlerRegistry, OnboardingHandlerRegistry>();

        builder.Services.AddSingleton<IEcosystemsApiClient, EcosystemsApiClient>();

        builder.Services.AddSingleton<IActionFlowApiClient, ActionFlowApiClient>();
        builder.Services.AddSingleton<IClientValueFulfiller, ThreadDatasetFulfiller>();
        builder.Services.AddSingleton<ClientValueFulfillerRegistry>();

        builder.Services.AddSingleton<IOnboardingHandler, MatterOnboardingHandler>();

        builder.Services.AddSingleton<ICommissioningBoundary, Reeve.Mobile.Platforms.Android.AndroidCommissioningBoundary>();

        builder.Services.AddSingleton<IThreadCredentialsBoundary, Reeve.Mobile.Platforms.Android.AndroidThreadCredentialsBoundary>();
        builder.Services.AddSingleton<IApiConfigurationStore, PreferencesApiConfigurationStore>();
        builder.Services.AddSingleton<IOfflineCacheStore, FileOfflineCacheStore>();
        builder.Services.AddSingleton<ExternalSignInWatchdog>(_ => new ExternalSignInWatchdog(new WebOidcAuthenticator()));
        builder.Services.AddSingleton<IOidcAuthenticator>(provider => provider.GetRequiredService<ExternalSignInWatchdog>());
        builder.Services.AddSingleton<IExternalSignInWatchdog>(provider => provider.GetRequiredService<ExternalSignInWatchdog>());
        builder.Services.AddSingleton<IAuthenticatorAppLauncher, MauiAuthenticatorAppLauncher>();
        builder.Services.AddSingleton<HostNavigator>();
        builder.Services.AddSingleton<IAppNavigator>(provider => provider.GetRequiredService<HostNavigator>());
        builder.Services.AddSingleton<IGeolocationService, MauiGeolocationService>();
        builder.Services.AddSingleton<ILocationPermissionService, MauiLocationPermissionService>();
        builder.Services.AddSingleton<ILocalNetworkPermission, MauiLocalNetworkPermission>();
        builder.Services.AddSingleton<IHostAddressResolver, DnsHostAddressResolver>();
        builder.Services.AddSingleton<ILocalNetworkAccess, LocalNetworkAccess>();
        builder.Services.AddSingleton<IDialogService, HostDialogService>();
        builder.Services.AddSingleton<ISignOutSheet, HostSignOutSheet>();
        builder.Services.AddSingleton<IAppVersionProvider, MauiAppVersionProvider>();
        builder.Services.AddSingleton<IPasskeyAuthenticator, Reeve.Mobile.Platforms.Android.AndroidPasskeyAuthenticator>();
        builder.Services.AddSingleton<IDeviceNameProvider, MauiDeviceNameProvider>();
        builder.Services.AddSingleton<PasskeyLoginCoordinator>();
        builder.Services.AddSingleton<PasskeyEnrollmentCoordinator>();
        builder.Services.AddSingleton<StepUpCoordinator>();
        builder.Services.AddSingleton<IStepUpPrompt, StepUpPrompt>();
        builder.Services.AddSingleton<IBootstrapPasswordFlowState, BootstrapPasswordFlowState>();
        builder.Services.AddSingleton<ISettingsService, MauiSettingsService>();
        builder.Services.AddSingleton<IInstallationIdFallbackStore>(sp =>
            (MauiSettingsService)sp.GetRequiredService<ISettingsService>());
        builder.Services.AddSingleton<IInstallationIdProvider, InstallationIdProvider>();
        builder.Services.AddSingleton<IBiometricAuthenticator, MauiBiometricAuthenticator>();
        builder.Services.AddSingleton(_ => new BiometricResumeLock(new BabyMonitorHead.AndroidElapsedRealtimeTimeProvider()));
        builder.Services.AddSingleton<IMainThreadDispatcher, MauiMainThreadDispatcher>();
        builder.Services.AddSingleton<IAppNotices, ToastAppNotices>();
        builder.Services.AddSingleton<IImmersiveMode, Reeve.Mobile.Platforms.Android.AndroidImmersiveMode>();
        builder.Services.AddSingleton<IDeviceHubConnectionFactory, SignalRDeviceHubConnectionFactory>();
        builder.Services.AddSingleton<INetworkAvailability>(_ => new Reeve.Mobile.Platforms.Android.AndroidNetworkAvailability(global::Android.App.Application.Context));
        builder.Services.AddSingleton<IDeviceUpdatesClient, DeviceUpdatesClient>();
        builder.Services.AddSingleton<INotificationPermissionService, MauiNotificationPermissionService>();
        builder.Services.AddSingleton<ILocalNotifier, Reeve.Mobile.Platforms.Android.AndroidLocalNotifier>();
        builder.Services.AddSingleton<INotificationApiClient, NotificationApiClient>();
        builder.Services.AddSingleton<INotificationCursorStore, PreferencesNotificationCursorStore>();
        builder.Services.AddSingleton<AutomationNotificationPresenter>();
        builder.Services.AddSingleton<AppLifecycleManager>();
        builder.Services.AddSingleton<BackgroundLocationReporter>();
        builder.Services.AddSingleton<ILocationReportStatus>(provider => provider.GetRequiredService<BackgroundLocationReporter>());
        builder.Services.AddSingleton<GpsTrackingService>();
        builder.Services.AddSingleton<IBackgroundServiceHost, MauiBackgroundServiceHost>();
        builder.Services.AddSingleton<IBackgroundServiceCoordinator, BackgroundServiceCoordinator>();

        builder.Services.AddSingleton<IBabyMonitorApiClient, BabyMonitorApiClient>();
        builder.Services.AddSingleton<IRoomStillSource, RoomStillSource>();
        builder.Services.AddSingleton<Reeve.Mobile.Core.Devices.CameraPreviewRequests>();
        builder.Services.AddSingleton<Reeve.Mobile.Core.Devices.ICameraStills>(sp => new Reeve.Mobile.Core.Devices.CameraStillCache(
            sp.GetRequiredService<IRoomStillSource>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Reeve.Mobile.Core.Devices.CameraPreviewRequests>()));
        builder.Services.AddSingleton(MonitorTimings.Default);
        builder.Services.AddSingleton<IAlarmPlayer>(_ => new BabyMonitorHead.AndroidAlarmPlayer(global::Android.App.Application.Context));
        builder.Services.AddSingleton<IDeadManSwitch>(_ => new BabyMonitorHead.AndroidDeadManSwitch(
            global::Android.App.Application.Context, message => global::Android.Util.Log.Info("BabyMonitor", message)));
        builder.Services.AddSingleton<IWakeLock>(_ => new BabyMonitorHead.AndroidWakeLock(global::Android.App.Application.Context));
        builder.Services.AddSingleton<IBabyMonitorLocalStore, PreferencesBabyMonitorLocalStore>();
        builder.Services.AddSingleton<IBabyMonitorNotifier>(provider => new BabyMonitorHead.AndroidBabyMonitorNotifier(
            global::Android.App.Application.Context, provider.GetRequiredService<IBabyMonitorLocalStore>()));
        builder.Services.AddSingleton<IAlarmReadiness>(provider => new BabyMonitorHead.AndroidAlarmReadiness(
            global::Android.App.Application.Context, provider.GetRequiredService<IBabyMonitorLocalStore>()));
        builder.Services.AddSingleton(provider => new BabyMonitorRuntime(
            provider.GetRequiredService<IBabyMonitorApiClient>(),
            provider.GetRequiredService<IDeviceUpdatesClient>(),
            provider.GetRequiredService<ISessionService>(),
            provider.GetRequiredService<IInstallationIdProvider>(),
            provider.GetRequiredService<IBabyMonitorLocalStore>(),
            provider.GetRequiredService<IAlarmPlayer>(),
            provider.GetRequiredService<IDeadManSwitch>(),
            provider.GetRequiredService<IWakeLock>(),
            provider.GetRequiredService<IBabyMonitorNotifier>(),
            new BabyMonitorHead.AndroidElapsedRealtimeTimeProvider(),
            provider.GetRequiredService<MonitorTimings>()));
        builder.Services.AddSingleton<IBabyMonitorSessions>(provider => provider.GetRequiredService<BabyMonitorRuntime>());
        builder.Services.AddSingleton<IBabyMonitorActivity>(provider => provider.GetRequiredService<BabyMonitorRuntime>());
        builder.Services.AddSingleton<IBabyMonitorAutoStop>(provider => provider.GetRequiredService<BabyMonitorRuntime>());
        builder.Services.AddSingleton<IAppVisibility>(provider => provider.GetRequiredService<AppLifecycleManager>());
        builder.Services.AddSingleton<ILocationReportingHost, MauiLocationReportingHost>();
        builder.Services.AddSingleton<ILocationSharingController, LocationSharingController>();
        builder.Services.AddSingleton<IBackgroundDeliveryController, BackgroundDeliveryController>();
        builder.Services.AddSingleton<SavedFavourites>();
        builder.Services.AddSingleton<IFavouritesService, FavouritesService>();
        builder.Services.AddSingleton<IViewModeService, ViewModeService>();

        builder.Services.AddSingleton<IWebViewSessionBridge, Reeve.Mobile.Platforms.Android.AndroidWebViewSessionBridge>();
        builder.Services.AddSingleton<DevicesFilterState>();

        builder.Services.AddSingleton<TwoFactorChallengeState>();

        builder.Services.AddSingleton<IChangeStripPresenter, HostChangeStripPresenter>();

        builder.Services.AddSingleton(TimeProvider.System);

        builder.Services.AddSingleton<Reeve.Mobile.Core.Devices.DeviceList>();

        builder.Services.AddSingleton<FavouritesWidgetSource>();

        builder.Services.AddSingleton<SystemControlsFeed>();
        builder.Services.AddSingleton<ISystemControlsFeed>(provider => provider.GetRequiredService<SystemControlsFeed>());
        builder.Services.AddSingleton<ISignedOutControlsPublisher>(provider => provider.GetRequiredService<SystemControlsFeed>());

        builder.Services.AddSingleton<QuickSettingsSceneSlots>();

        builder.Services.AddSingleton<Reeve.Mobile.Platforms.Android.ReeveShortcutPublisher>();
        builder.Services.AddSingleton<IShortcutPublisher>(
            provider => provider.GetRequiredService<Reeve.Mobile.Platforms.Android.ReeveShortcutPublisher>());
        builder.Services.AddSingleton<IBabyMonitorShortcut>(
            provider => provider.GetRequiredService<Reeve.Mobile.Platforms.Android.ReeveShortcutPublisher>());

        builder.Services.AddSingleton<IFavouritesChangeSignal>(
            provider => (IFavouritesChangeSignal)provider.GetRequiredService<IFavouritesService>());

        builder.Services.AddSingleton<DeviceSheetTarget>();

        builder.Services.AddSingleton(provider => new ExternalOpenRequests(provider.GetRequiredService<TimeProvider>()));

        builder.Services.AddSingleton<WidgetRefreshPump>();

        builder.Services.AddSingleton<Reeve.Mobile.Platforms.Android.AndroidWidgetUpdater>();
        builder.Services.AddSingleton<IWidgetUpdater>(
            provider => provider.GetRequiredService<Reeve.Mobile.Platforms.Android.AndroidWidgetUpdater>());

        builder.Services.AddSingleton<IWidgetRefreshScheduler, Reeve.Mobile.Platforms.Android.WidgetRefreshScheduler>();

        builder.Services.AddSingleton<IQuickSettingsTileRefresher, Reeve.Mobile.Platforms.Android.ReeveQuickSettingsTileRefresher>();

        builder.Services.AddSingleton<IQuickSettingsTileInstaller, SystemQuickSettingsTileInstaller>();

        builder.Services.AddSingleton<SessionSurfaceCoordinator>();

        builder.Services.AddTransient<LoginViewModel>();
        builder.Services.AddTransient<ChangePasswordViewModel>();

        builder.Services.AddTransient<TwoFactorChallengeViewModel>();
        builder.Services.AddTransient<HomeViewModel>();
        builder.Services.AddTransient<DeviceDetailViewModel>();
        builder.Services.AddTransient<AutomationsViewModel>();
        builder.Services.AddTransient<AuditViewModel>();
        builder.Services.AddTransient<UserManagementViewModel>();
        builder.Services.AddTransient<OnboardingViewModel>();
        builder.Services.AddTransient<LogicalDevicesViewModel>();
        builder.Services.AddTransient<LogicalDeviceDetailViewModel>();
        builder.Services.AddTransient<LocationViewModel>();
        builder.Services.AddTransient<SettingsViewModel>();
        builder.Services.AddTransient<HomeDashboardViewModel>();
        builder.Services.AddTransient<MapViewModel>();

        builder.Services.AddTransient<EcosystemsViewModel>();

        builder.Services.AddTransient<IntegrationActionsViewModel>();

        builder.Services.AddTransient<SecurityViewModel>();
        builder.Services.AddTransient<BackupCodesLowViewModel>();

        builder.Services.AddTransient<BabyMonitorViewModel>();
        builder.Services.AddTransient<BabyMonitorReadinessViewModel>();
        builder.Services.AddTransient<BabyMonitorSettingsViewModel>();

        builder.Services.AddTransient<LoginPage>();
        builder.Services.AddTransient<ChangePasswordPage>();

        builder.Services.AddTransient<TwoFactorChallengePage>();
        builder.Services.AddTransient<DeviceDetailPage>();
        builder.Services.AddTransient<OnboardingPage>();
        builder.Services.AddTransient<LogicalDeviceListPage>();
        builder.Services.AddTransient<LogicalDeviceDetailPage>();
        builder.Services.AddTransient<LocationPage>();
        builder.Services.AddTransient<SettingsPage>();

        builder.Services.AddTransient<EcosystemsPage>();

        builder.Services.AddTransient<IntegrationActionsPage>();

        builder.Services.AddTransient<SecurityPage>();
        builder.Services.AddTransient<BackupCodesLowPage>();

        builder.Services.AddTransient<BabyMonitorPage>();
        builder.Services.AddTransient<BabyMonitorReadinessPage>();
        builder.Services.AddTransient<BabyMonitorSettingsPage>();

        builder.Services.AddTransient<ShellHostPage>();
        builder.Services.AddTransient<HomePage>();
        builder.Services.AddTransient<DevicesPage>();
        builder.Services.AddTransient<MapPage>();

        var app = builder.Build();
        ServiceProviderAccessor.Services = app.Services;

        app.Services.GetRequiredService<SessionSurfaceCoordinator>();

        return app;
    }
}

internal sealed class HostChangeStripPresenter : IChangeStripPresenter
{
    public void Show(ChangeStripState state) => ShellHostPage.Current?.Show(state);
}
