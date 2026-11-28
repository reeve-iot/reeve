using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Pages;

namespace Reeve.Mobile.Infrastructure;

public sealed class HostNavigator : IAppNavigator
{
    private readonly DevicesFilterState devicesFilterState;

    private readonly DeviceSheetTarget? deviceSheetTarget;

    private readonly Func<bool> mayPush;

    public HostNavigator(DevicesFilterState devicesFilterState, DeviceSheetTarget? deviceSheetTarget = null)
        : this(devicesFilterState, deviceSheetTarget, static () => true)
    {
    }

    private HostNavigator(DevicesFilterState devicesFilterState, DeviceSheetTarget? deviceSheetTarget, Func<bool> mayPush)
    {
        this.devicesFilterState = devicesFilterState;
        this.deviceSheetTarget = deviceSheetTarget;
        this.mayPush = mayPush;
    }

    public HostNavigator Guarded(Func<bool> mayPush) => new(devicesFilterState, deviceSheetTarget, mayPush);

    public Task GoToLoginAsync()
    {
        return MainThread.InvokeOnMainThreadAsync(
            () => ShellHostPage.Current?.ShowLoginState() ?? Task.CompletedTask);
    }

    public Task GoToHomeAsync()
    {
        return MainThread.InvokeOnMainThreadAsync(
            () => ShellHostPage.Current?.ShowHomeState() ?? Task.CompletedTask);
    }

    public Task GoToChangePasswordAsync()
    {
        return MainThread.InvokeOnMainThreadAsync(() =>
            Navigation().PushModalAsync(ServiceProviderAccessor.GetRequiredService<ChangePasswordPage>()));
    }

    public Task GoToDeviceAsync(Guid deviceId) => GoToDeviceAsync(deviceId, channelIndex: null);

    public Task GoToDeviceAsync(Guid deviceId, int? channelIndex)
    {
        return AuthGatedNavigation.NavigateAsync(
            AuthGate(),
            pushAsync: () => PushOnMainThreadAsync(() =>
            {
                if (deviceSheetTarget is not null)
                {
                    deviceSheetTarget.PendingChannelIndex = channelIndex;
                }

                var page = ServiceProviderAccessor.GetRequiredService<DeviceDetailPage>();
                page.DeviceId = deviceId.ToString();
                return Navigation().PushModalAsync(page);
            }),
            redirectToLoginAsync: GoToLoginAsync);
    }

    public Task GoToSettingsAsync(string? settingsTarget)
    {
        _ = settingsTarget;
        return AuthGatedNavigation.NavigateAsync(
            AuthGate(),
            pushAsync: () => PushOnMainThreadAsync(() =>
                Navigation().PushModalAsync(ServiceProviderAccessor.GetRequiredService<SettingsPage>())),
            redirectToLoginAsync: GoToLoginAsync);
    }

    public Task GoToLogicalDeviceAsync(Guid logicalDeviceId)
    {
        return AuthGatedNavigation.NavigateAsync(
            AuthGate(),
            pushAsync: () => MainThread.InvokeOnMainThreadAsync(() =>
            {
                var page = ServiceProviderAccessor.GetRequiredService<LogicalDeviceDetailPage>();
                page.LogicalDeviceId = logicalDeviceId.ToString();
                return Navigation().PushModalAsync(page);
            }),
            redirectToLoginAsync: GoToLoginAsync);
    }

    public Task GoToDevicesAsync(Guid? roomId)
    {
        devicesFilterState.PendingRoomId = roomId;
        return MainThread.InvokeOnMainThreadAsync(
            () => ShellHostPage.Current?.ShowDevicesState() ?? Task.CompletedTask);
    }

    public Task GoToOnboardingAsync()
    {
        return AuthGatedNavigation.NavigateAsync(
            AuthGate(),
            pushAsync: () => PushOnMainThreadAsync(() =>
                Navigation().PushModalAsync(ServiceProviderAccessor.GetRequiredService<OnboardingPage>())),
            redirectToLoginAsync: GoToLoginAsync);
    }

    public Task GoToEcosystemsAsync()
    {
        return AuthGatedNavigation.NavigateAsync(
            AuthGate(),
            pushAsync: () => MainThread.InvokeOnMainThreadAsync(() =>
                Navigation().PushModalAsync(ServiceProviderAccessor.GetRequiredService<EcosystemsPage>())),
            redirectToLoginAsync: GoToLoginAsync);
    }

    public Task GoToTwoFactorChallengeAsync()
    {
        return MainThread.InvokeOnMainThreadAsync(() =>
            Navigation().PushModalAsync(ServiceProviderAccessor.GetRequiredService<TwoFactorChallengePage>()));
    }

    public Task GoBackAsync()
    {
        return MainThread.InvokeOnMainThreadAsync(() =>
        {
            if (Navigation().ModalStack.Count > 0)
            {
                return ShellHostPage.Current?.PopTopModalAsync() ?? Task.CompletedTask;
            }

            ShellHostPage.Current?.CloseSheet();
            return Task.CompletedTask;
        });
    }

    public Task GoToSecurityAsync()
    {
        return AuthGatedNavigation.NavigateAsync(
            AuthGate(),
            pushAsync: () => MainThread.InvokeOnMainThreadAsync(() =>
                Navigation().PushModalAsync(ServiceProviderAccessor.GetRequiredService<SecurityPage>())),
            redirectToLoginAsync: GoToLoginAsync);
    }

    public Task GoToBackupCodesLowAsync()
    {
        return AuthGatedNavigation.NavigateAsync(
            AuthGate(),
            pushAsync: () => MainThread.InvokeOnMainThreadAsync(() =>
                Navigation().PushModalAsync(ServiceProviderAccessor.GetRequiredService<BackupCodesLowPage>())),
            redirectToLoginAsync: GoToLoginAsync);
    }

    public Task GoToBabyMonitorAsync()
    {
        return AuthGatedNavigation.NavigateAsync(
            AuthGate(),
            pushAsync: () => PushOnMainThreadAsync(async () =>
            {
                var navigation = Navigation();
                if (!navigation.ModalStack.Any(page => page is BabyMonitorPage))
                {
                    await navigation.PushModalAsync(ServiceProviderAccessor.GetRequiredService<BabyMonitorPage>());
                    return;
                }

                while (navigation.ModalStack.Count > 0 && navigation.ModalStack[^1] is not BabyMonitorPage)
                {
                    await navigation.PopModalAsync();
                }
            }),
            redirectToLoginAsync: GoToLoginAsync);
    }

    public Task GoToBabyMonitorReadinessAsync() => PushBabyMonitorModalOnceAsync<BabyMonitorReadinessPage>();

    public Task GoToBabyMonitorSettingsAsync() => PushBabyMonitorModalOnceAsync<BabyMonitorSettingsPage>();

    public Task GoToIntegrationActionsAsync()
    {
        return AuthGatedNavigation.NavigateAsync(
            AuthGate(),
            pushAsync: () => MainThread.InvokeOnMainThreadAsync(() =>
                Navigation().PushModalAsync(ServiceProviderAccessor.GetRequiredService<IntegrationActionsPage>())),
            redirectToLoginAsync: GoToLoginAsync);
    }

    private Task PushBabyMonitorModalOnceAsync<TPage>()
        where TPage : Page
    {
        return AuthGatedNavigation.NavigateAsync(
            AuthGate(),
            pushAsync: () => MainThread.InvokeOnMainThreadAsync(() =>
            {
                var navigation = Navigation();
                return navigation.ModalStack.Any(page => page is TPage)
                    ? Task.CompletedTask
                    : navigation.PushModalAsync(ServiceProviderAccessor.GetRequiredService<TPage>());
            }),
            redirectToLoginAsync: GoToLoginAsync);
    }

    private Task PushOnMainThreadAsync(Func<Task> push) =>
        MainThread.InvokeOnMainThreadAsync(() => mayPush() ? push() : Task.CompletedTask);

    private static IAuthGate? AuthGate() => ShellHostPage.Current;

    private static INavigation Navigation() =>
        ShellHostPage.Current?.Navigation
        ?? throw new InvalidOperationException("No live host page is available to navigate.");
}
