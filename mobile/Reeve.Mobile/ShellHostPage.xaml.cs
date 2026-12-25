using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Scenes;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Infrastructure;
using Reeve.Mobile.Pages;

namespace Reeve.Mobile;

using Application = Microsoft.Maui.Controls.Application;

public partial class ShellHostPage : ContentPage, IAuthGate, ISheetOverlayHost, IChangeStripPresenter
{
    public static ShellHostPage? Current { get; private set; }

    private enum HostTab
    {
        Home,
        Devices,
        Map,
        Settings
    }

    private readonly TaskCompletionSource _hostReadyTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource _authResolvedTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly Dictionary<HostTab, ContentPage> pages = new();

    private readonly HostTabInitializationState<HostTab> tabInit = new();

    private HostTab activeTab = HostTab.Home;

    private bool appeared;
    private bool initialized;
    private bool isInitializingSession;
    private bool loginInitialized;
    private bool subscribedToWindow;

    private bool loginStateShown;

    private bool? appliedAuthenticated;

    private ISessionService? sessionService;
    private LoginPage? loginPage;
    private CancellationTokenSource? sheetCts;

    private CancellationTokenSource? changeStripCts;

    private BalancedEventSubscription? sessionSubscription;

    private readonly ScreenLock screenLock;

    private Window? lockWindow;

    public ShellHostPage()
    {
        InitializeComponent();
        Current = this;
        screenLock = new ScreenLock(
            new LockCoverSurface(this),
            ServiceProviderAccessor.GetRequiredService<ISessionService>(),
            ServiceProviderAccessor.GetRequiredService<ISettingsService>(),
            ServiceProviderAccessor.GetRequiredService<IBiometricAuthenticator>());
        UpdateTabVisuals();
    }

    public Task HostReady => _hostReadyTcs.Task;

    public Task AuthResolved => _authResolvedTcs.Task;

    public bool IsAuthenticated => sessionService?.IsAuthenticated ?? false;

    async Task<bool> IAuthGate.AwaitAuthResolvedAsync()
    {
        await AuthResolved;
        return await screenLock.WhenUnlockedAsync();
    }

    public async Task WhenOpenAsync()
    {
        await AuthResolved;
        if (Window is { } window)
        {
            await WhenActivatedAsync(window);
        }

        await screenLock.WhenUnlockedAsync();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();

        if (!subscribedToWindow)
        {
            subscribedToWindow = true;
            if (lockWindow is null && Window is { } window)
            {
                lockWindow = window;
                window.Destroying += OnWindowDestroying;
            }

            if (Application.Current is { } app)
            {
                app.RequestedThemeChanged += OnRequestedThemeChanged;
            }

            EnsureSessionSubscription().Attach();
        }

        if (!appeared)
        {
            appeared = true;
            _hostReadyTcs.TrySetResult();
        }

        if (initialized)
        {
            ReconcileSessionOnReappear();
            return;
        }

        _ = InitializeSessionOnceAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();

        if (subscribedToWindow)
        {
            subscribedToWindow = false;
            if (Application.Current is { } app)
            {
                app.RequestedThemeChanged -= OnRequestedThemeChanged;
            }

            sessionSubscription?.Detach();
        }

        sheetCts?.Cancel();
        changeStripCts?.Cancel();
        changeStripCts?.Dispose();
        changeStripCts = null;
        ChangeStripOverlay.CancelAnimations();
        SheetScrim.CancelAnimations();
        if (SheetContainer.Content is { } content)
        {
            content.CancelAnimations();
        }
    }

    private static async Task EnsureLocalNetworkAccessAsync()
    {
        try
        {
            var configuration = ServiceProviderAccessor.GetRequiredService<IApiConfigurationStore>();
            if (await configuration.GetBaseUrlAsync() is { Length: > 0 } baseUrl)
            {
                await ServiceProviderAccessor.GetRequiredService<ILocalNetworkAccess>().EnsureAsync(baseUrl, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"ShellHostPage: local network permission not settled — {ex.Message}");
        }
    }

    private async Task InitializeSessionOnceAsync()
    {
        if (initialized)
        {
            return;
        }

        initialized = true;
        isInitializingSession = true;

        var authenticated = false;
        try
        {
            var session = sessionService ??= ServiceProviderAccessor.GetRequiredService<ISessionService>();

            await EnsureLocalNetworkAccessAsync();

            await session.InitializeAsync();

            await screenLock.UnlockOnStartAsync();

            authenticated = session.IsAuthenticated;

            _ = ServiceProviderAccessor.Services
                .GetService<SessionSurfaceCoordinator>()?
                .EnsureCurrentStateAppliedAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ShellHost] session initialization failed: {ex}");
            authenticated = false;
        }

        await AuthGateResolver.ResolveAndReleaseAsync(
            () => ApplyState(authenticated),
            () =>
            {
                isInitializingSession = false;
                _authResolvedTcs.TrySetResult();
            },
            ex => System.Diagnostics.Debug.WriteLine($"[ShellHost] applying resolved auth state failed: {ex}"));
    }

    private BalancedEventSubscription EnsureSessionSubscription()
    {
        var session = sessionService ??= ServiceProviderAccessor.GetRequiredService<ISessionService>();
        return sessionSubscription ??= new BalancedEventSubscription(
            () => session.SessionChanged += OnSessionChanged,
            () => session.SessionChanged -= OnSessionChanged);
    }

    private async Task<BiometricAuthenticationOutcome> PromptWhenResumedAsync(IBiometricAuthenticator biometricAuthenticator)
    {
        while (Window is { } window)
        {
            await WhenActivatedAsync(window);
            await Dispatcher.DispatchAsync(() => { });
            if (window.IsActivated)
            {
                return await biometricAuthenticator.AuthenticateAsync("Unlock Reeve");
            }
        }

        return BiometricAuthenticationOutcome.Interrupted;
    }

    private static async Task WhenActivatedAsync(Window window)
    {
        if (window.IsActivated)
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
                await activated.Task;
            }
        }
        finally
        {
            window.Activated -= OnActivated;
        }
    }

    public void RelockAfterBackground() => _ = RelockAfterBackgroundAsync();

    private async Task RelockAfterBackgroundAsync()
    {
        try
        {
            await screenLock.RelockAsync();
            if (sessionService is { IsAuthenticated: false } && appliedAuthenticated != false)
            {
                await ApplyState(false);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ShellHost] biometric relock on resume failed: {ex}");
        }
    }

    private void OnWindowDestroying(object? sender, EventArgs e)
    {
        if (lockWindow is { } window)
        {
            window.Destroying -= OnWindowDestroying;
            lockWindow = null;
        }

        screenLock.Close();
    }

    private static void MoveTaskToBackground() =>
        Microsoft.Maui.ApplicationModel.Platform.CurrentActivity?.MoveTaskToBack(true);

    private async Task RemoveLockCoverAsync(BiometricLockPage cover)
    {
        try
        {
            if (!Navigation.ModalStack.Contains(cover))
            {
                return;
            }

            while (Navigation.ModalStack.Count > 0)
            {
                var top = Navigation.ModalStack[^1];
                await Navigation.PopModalAsync(animated: false);
                if (ReferenceEquals(top, cover))
                {
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ShellHost] removing the lock cover failed: {ex}");
        }
    }

    private async void OnSessionChanged(object? sender, EventArgs e)
    {
        var session = (ISessionService)sender!;

        await MainThread.InvokeOnMainThreadAsync(() => AuthGateResolver.ResolveAndReleaseAsync(
            () => SessionReconciliation.ShouldApplyOnSessionChanged(
                    isInitializingSession, appliedAuthenticated, session.IsAuthenticated)
                ? ApplyState(session.IsAuthenticated)
                : Task.CompletedTask,
            ReleaseAuthGateAfterInitialization,
            ex => System.Diagnostics.Debug.WriteLine($"[ShellHost] applying session-changed auth state failed: {ex}")));
    }

    private void ReleaseAuthGateAfterInitialization()
    {
        if (!isInitializingSession)
        {
            _authResolvedTcs.TrySetResult();
        }
    }

    private Task ApplyState(bool isAuthenticated)
    {
        appliedAuthenticated = isAuthenticated;
        return isAuthenticated ? ShowHomeState() : ShowLoginState();
    }

    private void ReconcileSessionOnReappear()
    {
        var session = sessionService;
        if (session is null
            || !SessionReconciliation.ShouldReapply(
                initialized, isInitializingSession, appliedAuthenticated, session.IsAuthenticated))
        {
            return;
        }

        _ = MainThread.InvokeOnMainThreadAsync(() => AuthGateResolver.ResolveAndReleaseAsync(
            () => ApplyState(session.IsAuthenticated),
            ReleaseAuthGateAfterInitialization,
            ex => System.Diagnostics.Debug.WriteLine($"[ShellHost] reconciling session state on reappear failed: {ex}")));
    }

    public async Task ShowHomeState()
    {
        await DismissHostOverlaysAsync();
        LoginHost.IsVisible = false;
        ShellRoot.IsVisible = true;

        loginStateShown = false;

        SelectTab(HostTab.Home);
    }

    public Task ShowDevicesState()
    {
        SelectTab(HostTab.Devices);
        return Task.CompletedTask;
    }

    public async Task ShowLoginState()
    {
        var entry = loginStateShown ? LoginScreenEntry.Reasserted : LoginScreenEntry.SessionEnded;
        loginStateShown = true;

        await DismissHostOverlaysAsync();
        screenLock.SessionEnded();
        ShellRoot.IsVisible = false;

        ResetSessionState();

        loginPage ??= ServiceProviderAccessor.GetRequiredService<LoginPage>();

        HostContentBinder.HostPageContent(LoginHost, loginPage);
        LoginHost.IsVisible = true;

        if (!loginInitialized && loginPage.BindingContext is LoginViewModel loginViewModel)
        {
            loginInitialized = true;
            _ = ObserveInitializationAsync(loginViewModel.EnterAsync(entry));
        }
    }

    private void ResetSessionState()
    {
        tabInit.Reset();

        foreach (var page in pages.Values)
        {
            (page.BindingContext as IDisposable)?.Dispose();
        }

        pages.Clear();
        ContentHost.Content = null;

        loginInitialized = false;

        ServiceProviderAccessor.Services.GetService<DevicesFilterState>()?.Clear();
    }

    private Task DismissHostOverlaysAsync()
    {
        if (Navigation is { } navigation)
        {
            return HostOverlayReset.DismissAsync(new MauiModalStack(navigation), this);
        }

        CloseSheet();
        return Task.CompletedTask;
    }

    private sealed class MauiModalStack : IModalStackNavigation
    {
        private readonly INavigation navigation;

        public MauiModalStack(INavigation navigation) => this.navigation = navigation;

        public int ModalStackCount => navigation.ModalStack.Count;

        public Task PopModalAsync() => navigation.PopModalAsync();
    }

    public void ShowSheet(View content)
    {
        sheetCts?.Cancel();
        sheetCts = new CancellationTokenSource();

        SheetContainer.Content = content;
        SheetScrim.Opacity = 0;
        SheetOverlay.IsVisible = true;

        _ = AnimateSheetInAsync(content, sheetCts.Token);
    }

    public void CloseSheet()
    {
        if (!SheetOverlay.IsVisible)
        {
            return;
        }

        sheetCts?.Cancel();
        _ = AnimateSheetOutAsync(SheetContainer.Content);
    }

    private async Task AnimateSheetInAsync(View content, CancellationToken token)
    {
        await Task.Yield();
        var offset = content.Height > 0 ? content.Height : 320;
        content.TranslationY = offset;

        try
        {
            await Task.WhenAll(
                SheetScrim.FadeToAsync(0.62, 240, Easing.CubicOut),
                content.TranslateToAsync(0, 0, 240, Easing.CubicOut));
        }
        catch (OperationCanceledException)
        {
        }

        _ = token;
    }

    private async Task AnimateSheetOutAsync(View? content)
    {
        if (content is not null)
        {
            var offset = content.Height > 0 ? content.Height : 320;
            try
            {
                await Task.WhenAll(
                    SheetScrim.FadeToAsync(0, 180, Easing.CubicIn),
                    content.TranslateToAsync(0, offset, 180, Easing.CubicIn));
            }
            catch (OperationCanceledException)
            {
            }
        }

        SheetOverlay.IsVisible = false;
        SheetContainer.Content = null;
    }

    public void Show(ChangeStripState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        var old = changeStripCts;
        old?.Cancel();
        old?.Dispose();
        var cts = changeStripCts = new CancellationTokenSource();

        _ = MainThread.InvokeOnMainThreadAsync(() => AnimateChangeStripAsync(state, cts.Token));
    }

    private async Task AnimateChangeStripAsync(ChangeStripState state, CancellationToken token)
    {
        ChangeStripOverlay.CancelAnimations();
        ChangeStripOverlay.Message = state.Message;

        if (!state.Visible)
        {
            ChangeStripOverlay.Opacity = 0;
            ChangeStripOverlay.IsVisible = false;
            return;
        }

        ChangeStripOverlay.Opacity = 0;
        ChangeStripOverlay.IsVisible = true;

        try
        {
            await ChangeStripOverlay.FadeToAsync(1, 180, Easing.CubicOut);
            await Task.Delay(3000, token);
            await ChangeStripOverlay.FadeToAsync(0, 240, Easing.CubicIn);
            ChangeStripOverlay.IsVisible = false;
        }
        catch (OperationCanceledException)
        {
        }
    }

    protected override bool OnBackButtonPressed()
    {
        if (SheetOverlay.IsVisible)
        {
            CloseSheet();
            return true;
        }

        if (Navigation is { ModalStack.Count: > 0 })
        {
            _ = PopTopModalAsync();
            return true;
        }

        return base.OnBackButtonPressed();
    }

    public Task PopTopModalAsync()
    {
        var navigation = Navigation;
        return navigation.ModalStack.Count > 0 && navigation.ModalStack[^1] is not BiometricLockPage
            ? navigation.PopModalAsync()
            : Task.CompletedTask;
    }

    private void OnHomeTapped(object? sender, TappedEventArgs e) => SelectTab(HostTab.Home);

    private void OnDevicesTapped(object? sender, TappedEventArgs e) => SelectTab(HostTab.Devices);

    private void OnMapTapped(object? sender, TappedEventArgs e) => SelectTab(HostTab.Map);

    private void OnSettingsTapped(object? sender, TappedEventArgs e) => SelectTab(HostTab.Settings);

    private void OnScrimTapped(object? sender, TappedEventArgs e) => CloseSheet();

    private void SelectTab(HostTab tab)
    {
        activeTab = tab;
        var page = ResolvePage(tab);

        HostContentBinder.HostPageContent(ContentHost, page);
        UpdateTabVisuals();

        if (page.BindingContext is IHostTabActivation activatable)
        {
            activatable.OnHostTabActivated();
        }

        if (tabInit.NeedsInitialization(tab)
            && HostTabInitializer.TryInvokeInitialize(page.BindingContext, out var init))
        {
            tabInit.MarkInitialized(tab);
            _ = ObserveInitializationAsync(init);
        }
    }

    private static async Task ObserveInitializationAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ShellHost] screen initialization failed: {ex}");
        }
    }

    private ContentPage ResolvePage(HostTab tab)
    {
        if (pages.TryGetValue(tab, out var existing))
        {
            return existing;
        }

        ContentPage page = tab switch
        {
            HostTab.Home => ServiceProviderAccessor.GetRequiredService<HomePage>(),
            HostTab.Devices => ServiceProviderAccessor.GetRequiredService<DevicesPage>(),
            HostTab.Map => ServiceProviderAccessor.GetRequiredService<MapPage>(),
            HostTab.Settings => ServiceProviderAccessor.GetRequiredService<SettingsPage>(),
            _ => throw new ArgumentOutOfRangeException(nameof(tab), tab, null)
        };

        pages[tab] = page;
        return page;
    }

    private void UpdateTabVisuals()
    {
        var active = ThemeColor("TxtDark", "TxtLight");
        var inactive = ThemeColor("MutDark", "MutLight");

        SetTabVisual(HomeIcon, HomeLabel, HomePill, activeTab == HostTab.Home, active, inactive);
        SetTabVisual(DevicesIcon, DevicesLabel, DevicesPill, activeTab == HostTab.Devices, active, inactive);
        SetTabVisual(MapIcon, MapLabel, MapPill, activeTab == HostTab.Map, active, inactive);
        SetTabVisual(SettingsIcon, SettingsLabel, SettingsPill, activeTab == HostTab.Settings, active, inactive);
    }

    private static void SetTabVisual(Microsoft.Maui.Controls.Shapes.Path icon, Label label, BoxView pill, bool isActive, Color active, Color inactive)
    {
        var tint = isActive ? active : inactive;
        icon.Fill = new SolidColorBrush(tint);
        label.TextColor = tint;
        label.FontAttributes = isActive ? FontAttributes.Bold : FontAttributes.None;
        pill.IsVisible = isActive;
    }

    private static Color ThemeColor(string darkKey, string lightKey)
    {
        var app = Application.Current;
        var key = app?.RequestedTheme == AppTheme.Light ? lightKey : darkKey;
        if (app?.Resources.TryGetValue(key, out var value) == true && value is Color color)
        {
            return color;
        }

        return Colors.Gray;
    }

    private void OnRequestedThemeChanged(object? sender, AppThemeChangedEventArgs e) =>
        MainThread.BeginInvokeOnMainThread(UpdateTabVisuals);

    private sealed class LockCoverSurface : IScreenLockSurface
    {
        private readonly ShellHostPage host;
        private BiometricLockPage? cover;

        public LockCoverSurface(ShellHostPage host) => this.host = host;

        public Task ShowCoverAsync()
        {
            cover = new BiometricLockPage(MoveTaskToBackground);
            return host.Navigation.PushModalAsync(cover, animated: false);
        }

        public Task RemoveCoverAsync() => cover is { } shown ? host.RemoveLockCoverAsync(shown) : Task.CompletedTask;

        public Task<BiometricAuthenticationOutcome> PromptInForegroundAsync() =>
            host.PromptWhenResumedAsync(ServiceProviderAccessor.GetRequiredService<IBiometricAuthenticator>());

        public Task<BiometricLockChoice> AskAsync() =>
            cover?.AskAsync() ?? Task.FromResult(BiometricLockChoice.Unlock);

        public void MoveToBackground() => MoveTaskToBackground();
    }
}
