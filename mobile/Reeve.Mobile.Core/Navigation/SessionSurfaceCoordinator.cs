using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Core.Navigation;

public sealed class SessionSurfaceCoordinator : IDisposable
{
    public const string SignedOutMessage = "Sign in to Reeve";

    public static readonly TimeSpan SignInSurfaceTimeout = TimeSpan.FromSeconds(20);

    private readonly ISessionService sessionService;
    private readonly IShortcutPublisher? shortcutPublisher;
    private readonly QuickSettingsSceneSlots? quickSettingsSceneSlots;
    private readonly IQuickSettingsTileRefresher? quickSettingsTileRefresher;
    private readonly IWidgetUpdater[] widgetUpdaters;
    private readonly IWidgetRefreshScheduler? widgetRefreshScheduler;
    private readonly DeviceSheetTarget? deviceSheetTarget;
    private readonly IViewModeService? viewModeService;
    private readonly ICameraStills cameraStills;
    private readonly ISignedOutControlsPublisher? signedOutControlsPublisher;
    private readonly IOfflineCacheStore? offlineCacheStore;
    private readonly ITwoFactorEnrollmentState? twoFactorEnrollmentState;
    private readonly IPasskeyRecoveryCodeState? passkeyRecoveryCodeState;
    private readonly ISystemClipboard? systemClipboard;
    private readonly IBabyMonitorSessions babyMonitor;
    private readonly BackgroundLocationReporter? locationReporter;
    private readonly INotificationCursorStore? notificationCursorStore;
    private readonly SavedFavourites? savedFavourites;
    private readonly Action<string> log;
    private readonly TimeSpan signInSurfaceTimeout;
    private readonly TimeProvider time;

    private readonly Lock gate = new();
    private bool? appliedAuthenticated;
    private Task pending = Task.CompletedTask;
    private bool disposed;

    public SessionSurfaceCoordinator(
        ISessionService sessionService,
        IBabyMonitorSessions babyMonitor,
        ICameraStills cameraStills,
        IShortcutPublisher? shortcutPublisher = null,
        QuickSettingsSceneSlots? quickSettingsSceneSlots = null,
        IQuickSettingsTileRefresher? quickSettingsTileRefresher = null,
        IEnumerable<IWidgetUpdater>? widgetUpdaters = null,
        IWidgetRefreshScheduler? widgetRefreshScheduler = null,
        DeviceSheetTarget? deviceSheetTarget = null,
        ISignedOutControlsPublisher? signedOutControlsPublisher = null,
        IOfflineCacheStore? offlineCacheStore = null,
        ITwoFactorEnrollmentState? twoFactorEnrollmentState = null,
        IPasskeyRecoveryCodeState? passkeyRecoveryCodeState = null,
        ISystemClipboard? systemClipboard = null,
        Action<string>? log = null,
        TimeSpan? signInSurfaceTimeout = null,
        IViewModeService? viewModeService = null,
        TimeProvider? timeProvider = null,
        BackgroundLocationReporter? locationReporter = null,
        INotificationCursorStore? notificationCursorStore = null,
        SavedFavourites? savedFavourites = null)
    {
        this.sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        this.shortcutPublisher = shortcutPublisher;
        this.quickSettingsSceneSlots = quickSettingsSceneSlots;
        this.quickSettingsTileRefresher = quickSettingsTileRefresher;
        this.widgetUpdaters = widgetUpdaters?.Where(u => u is not null).ToArray() ?? Array.Empty<IWidgetUpdater>();
        this.widgetRefreshScheduler = widgetRefreshScheduler;
        this.deviceSheetTarget = deviceSheetTarget;
        this.viewModeService = viewModeService;
        this.cameraStills = cameraStills ?? throw new ArgumentNullException(nameof(cameraStills));
        this.signedOutControlsPublisher = signedOutControlsPublisher;
        this.offlineCacheStore = offlineCacheStore;
        this.twoFactorEnrollmentState = twoFactorEnrollmentState;
        this.passkeyRecoveryCodeState = passkeyRecoveryCodeState;
        this.systemClipboard = systemClipboard;
        this.babyMonitor = babyMonitor;
        this.locationReporter = locationReporter;
        this.notificationCursorStore = notificationCursorStore;
        this.savedFavourites = savedFavourites;
        this.log = log ?? (message => System.Diagnostics.Debug.WriteLine(message));
        this.signInSurfaceTimeout = signInSurfaceTimeout ?? SignInSurfaceTimeout;
        time = timeProvider ?? TimeProvider.System;

        this.sessionService.SessionChanged += OnSessionChanged;
    }

    public Task Completion
    {
        get
        {
            lock (gate)
            {
                return pending;
            }
        }
    }

    public Task EnsureCurrentStateAppliedAsync(bool allowScrub = false)
    {
        var authenticated = sessionService.IsAuthenticated;
        if (!authenticated && !allowScrub)
        {
            return Completion;
        }

        return ApplyIfChanged(authenticated);
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        var authenticated = sessionService.IsAuthenticated;

        if (!authenticated && e is not SessionChangedEventArgs { IsAuthoritativeTeardown: true })
        {
            log("SessionSurfaceCoordinator: a session change reported no session without proving a teardown "
                + "(a base-URL change, or an unverified cold start) — the surfaces are left intact; only an "
                + "authoritative teardown scrubs them.");
            return;
        }

        ApplyIfChanged(authenticated);
    }

    private Task ApplyIfChanged(bool authenticated)
    {
        lock (gate)
        {
            if (disposed || appliedAuthenticated == authenticated)
            {
                return pending;
            }

            appliedAuthenticated = authenticated;
            pending = ContinueWithTransitionAsync(pending, authenticated);
            return pending;
        }
    }

    private async Task ContinueWithTransitionAsync(Task previous, bool authenticated)
    {
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        if (authenticated)
        {
            await OnSignedInAsync().ConfigureAwait(false);
        }
        else
        {
            await ScrubAllSurfacesAsync().ConfigureAwait(false);
        }
    }

    private async Task OnSignedInAsync()
    {
        await InvokeBoundedAsync(
            "saved favourites",
            savedFavourites,
            saved => saved.DropAnotherUsersCopyAsync()).ConfigureAwait(false);

        await InvokeBoundedAsync(
            "widget refresh scheduler",
            widgetRefreshScheduler,
            scheduler => scheduler.ScheduleAsync()).ConfigureAwait(false);

        await InvokeBoundedAsync(
            "quick settings slots",
            quickSettingsSceneSlots,
            slots => slots.EnsureSlotOwnerAsync(sessionService.CurrentUser?.Id)).ConfigureAwait(false);

        await InvokeBoundedAsync(
            "shortcuts",
            shortcutPublisher,
            publisher => publisher.EnablePinnedAsync()).ConfigureAwait(false);

        if (widgetUpdaters.Length == 0)
        {
            LogMissing("widgets");
        }
        else
        {
            foreach (var updater in widgetUpdaters)
            {
                await InvokeBoundedAsync("widget", updater, u => u.RefreshAsync()).ConfigureAwait(false);
            }
        }

        await InvokeBoundedAsync(
            "signed-out controls publisher",
            signedOutControlsPublisher,
            publisher => publisher.PublishSignedInAsync()).ConfigureAwait(false);

        await InvokeBoundedAsync(
            "baby monitor owner",
            babyMonitor,
            monitor => monitor.EnsureOwnerAsync(sessionService.CurrentUser?.Id)).ConfigureAwait(false);
    }

    private async Task ScrubAllSurfacesAsync()
    {
        Invoke("two-factor enrollment carrier", twoFactorEnrollmentState, state => state.Clear());

        Invoke("passkey recovery-code carrier", passkeyRecoveryCodeState, state => state.Clear());

        Invoke("location retry queue", locationReporter, reporter => reporter.ClearPending());

        Invoke("notification cursor", notificationCursorStore, store => store.Clear());

        Invoke("system clipboard", systemClipboard, clipboard =>
        {
            if (!SensitiveClipScrub.ShouldClearAtSignOut(clipboard.CurrentClipLabel))
            {
                log("SessionSurfaceCoordinator: the clipboard holds no clip this app wrote — left untouched, "
                    + "because clearing it would destroy something the user copied elsewhere.");
                return;
            }

            clipboard.ClearPrimaryClip();
        });

        var scrub = DynamicShortcutPlan.SignedOut();

        if (scrub.RemoveAll)
        {
            await InvokeAsync(
                "shortcuts",
                shortcutPublisher,
                publisher => publisher.RemoveAllAsync()).ConfigureAwait(false);
        }

        if (scrub.DisablePinned)
        {
            await InvokeAsync(
                "pinned shortcuts",
                shortcutPublisher,
                publisher => publisher.DisablePinnedAsync(scrub.DisabledMessage ?? SignedOutMessage)).ConfigureAwait(false);
        }

        Invoke("quick settings slots", quickSettingsSceneSlots, slots => slots.DisarmAll());

        await InvokeAsync(
            "quick settings tiles",
            quickSettingsTileRefresher,
            refresher => refresher.RequestRelabelAsync()).ConfigureAwait(false);

        if (widgetUpdaters.Length == 0)
        {
            LogMissing("widgets");
        }
        else
        {
            foreach (var updater in widgetUpdaters)
            {
                await InvokeAsync("widget", updater, u => u.RefreshAsync()).ConfigureAwait(false);
            }
        }

        await InvokeAsync(
            "widget refresh scheduler",
            widgetRefreshScheduler,
            scheduler => scheduler.CancelAsync()).ConfigureAwait(false);

        Invoke("device sheet target", deviceSheetTarget, target => target.Clear());
        Invoke("view mode", viewModeService, viewMode => viewMode.Reset());
        Invoke("camera stills", cameraStills, stills => stills.Clear());

        await InvokeAsync(
            "signed-out controls publisher",
            signedOutControlsPublisher,
            publisher => publisher.PublishSignedOutAsync()).ConfigureAwait(false);

        await InvokeAsync(
            "offline cache",
            offlineCacheStore,
            cache => cache.ClearAllAsync()).ConfigureAwait(false);
    }

    private async Task InvokeAsync<T>(string surface, T? target, Func<T, Task> action)
        where T : class
    {
        if (target is null)
        {
            LogMissing(surface);
            return;
        }

        try
        {
            await action(target).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogFailed(surface, ex);
        }
    }

    private async Task InvokeBoundedAsync<T>(string surface, T? target, Func<T, Task> action)
        where T : class
    {
        if (target is null)
        {
            LogMissing(surface);
            return;
        }

        Task work;
        try
        {
            work = action(target) ?? Task.CompletedTask;
        }
        catch (Exception ex)
        {
            LogFailed(surface, ex);
            return;
        }

        if (!work.IsCompleted)
        {
            using var timeoutSource = new CancellationTokenSource();
            var timeout = Task.Delay(signInSurfaceTimeout, time, timeoutSource.Token);
            if (await Task.WhenAny(work, timeout).ConfigureAwait(false) != work)
            {
                LogTimedOut(surface);
                _ = work.ContinueWith(
                    faulted => LogFailed(surface, faulted.Exception!.GetBaseException()),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return;
            }

            await timeoutSource.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await work.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogFailed(surface, ex);
        }
    }

    private void Invoke<T>(string surface, T? target, Action<T> action)
        where T : class
    {
        if (target is null)
        {
            LogMissing(surface);
            return;
        }

        try
        {
            action(target);
        }
        catch (Exception ex)
        {
            LogFailed(surface, ex);
        }
    }

    private void LogMissing(string surface) =>
        log($"SessionSurfaceCoordinator: {surface} surface is not registered — skipped.");

    private void LogFailed(string surface, Exception ex) =>
        log($"SessionSurfaceCoordinator: {surface} surface failed — {ex.GetType().Name}: {ex.Message}");

    private void LogTimedOut(string surface) =>
        log($"SessionSurfaceCoordinator: {surface} surface did not complete within {signInSurfaceTimeout} — "
            + "abandoned so the session transition chain (and the next sign-out scrub behind it) can continue.");

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }

        sessionService.SessionChanged -= OnSessionChanged;
    }
}
