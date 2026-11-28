using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Core.Services;

public sealed class AppLifecycleManager : IAppVisibility
{
    private readonly IDeviceUpdatesClient deviceUpdatesClient;
    private readonly IOnboardingHandlerRegistry onboardingRegistry;
    private readonly IExternalSignInWatchdog externalSignInWatchdog;
    private readonly ISettingsService settingsService;
    private readonly ISessionService sessionService;
    private readonly IBabyMonitorActivity babyMonitor;
    private bool wasConnectedBeforeSuspend;

    private readonly SemaphoreSlim reconcileGate = new(1, 1);
    private int lifecycleGeneration;
    private volatile HubWish wish;

    public AppLifecycleManager(
        IDeviceUpdatesClient deviceUpdatesClient,
        IOnboardingHandlerRegistry onboardingRegistry,
        IExternalSignInWatchdog externalSignInWatchdog,
        ISettingsService settingsService,
        ISessionService sessionService,
        IBabyMonitorActivity babyMonitor)
    {
        this.deviceUpdatesClient = deviceUpdatesClient;
        this.onboardingRegistry = onboardingRegistry;
        this.externalSignInWatchdog = externalSignInWatchdog;
        this.settingsService = settingsService;
        this.sessionService = sessionService;
        this.babyMonitor = babyMonitor;
    }

    public bool IsVisible { get; private set; } = true;

    public event Action<bool>? VisibilityChanged;

    public async Task OnResumeAsync(CancellationToken cancellationToken = default)
    {
        externalSignInWatchdog.OnAppResumed();

        Interlocked.Increment(ref lifecycleGeneration);
        if (wasConnectedBeforeSuspend)
        {
            wish = HubWish.Connected;
        }

        await SetVisibleAsync(true);

        await ResumePendingOnboardingAsync(cancellationToken);

        await ReconcileAsync(cancellationToken);
    }

    private async Task ResumePendingOnboardingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await onboardingRegistry.ResumeAllPendingAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AppLifecycleManager: onboarding resume sweep failed — {ex.Message}");
        }
    }

    public async Task OnSuspendAsync(CancellationToken cancellationToken = default)
    {
        wasConnectedBeforeSuspend = true;
        var generation = Interlocked.Increment(ref lifecycleGeneration);

        var hiding = SetVisibleAsync(false);

        var keep = (sessionService.IsAuthenticated && babyMonitor.HasLiveSessions)
            || await WantsNotificationsWhileClosedAsync(cancellationToken);
        if (Volatile.Read(ref lifecycleGeneration) == generation)
        {
            if (!keep)
            {
                wish = HubWish.Disconnected;
            }
            else if (wish == HubWish.Disconnected)
            {
                wish = HubWish.None;
            }
        }

        await ReconcileAsync(cancellationToken);
        await hiding;
    }

    private async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        try
        {
            await reconcileGate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var target = wish;
        try
        {
            if (target == HubWish.Connected)
            {
                await deviceUpdatesClient.StartAsync(cancellationToken);
            }
            else if (target == HubWish.Disconnected)
            {
                await deviceUpdatesClient.StopAsync(cancellationToken);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AppLifecycleManager: SignalR {target} failed — {ex.Message}");
        }
        finally
        {
            reconcileGate.Release();
        }
    }

    private async Task SetVisibleAsync(bool visible)
    {
        IsVisible = visible;
        try
        {
            VisibilityChanged?.Invoke(visible);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AppLifecycleManager: visibility subscriber failed — {ex.Message}");
        }

        try
        {
            await deviceUpdatesClient.SetAppVisibleAsync(visible);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AppLifecycleManager: device stream visibility failed — {ex.Message}");
        }
    }

    private async Task<bool> WantsNotificationsWhileClosedAsync(CancellationToken cancellationToken)
    {
        if (!sessionService.IsAuthenticated)
        {
            return false;
        }

        try
        {
            return await settingsService.GetNotifyWhenClosedEnabledAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AppLifecycleManager: notify-when-closed read failed — {ex.Message}");
            return false;
        }
    }

    private enum HubWish
    {
        None,
        Connected,
        Disconnected,
    }
}
