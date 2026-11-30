using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class IntegrationActionsEntryTests
{
    private static (SettingsViewModel Vm, FakeNavigator Navigator) Build(CurrentUserResponse? user)
    {
        var navigator = new FakeNavigator();
        var vm = new SettingsViewModel(
            new FakeReeveApiClient(),
            new FakeDialogService(),
            new FakeGeolocationService(),
            new FakeSettingsService(),
            new FakeBiometricAuthenticator(),
            new FakeOnboardingApiClient(),
            new FakeAppVersionProvider(), new RecordingBabyMonitorSessions(),
            new FakeSessionService { CurrentUser = user },
            null,
            null,
            null,
            navigator);

        return (vm, navigator);
    }

    private static CurrentUserResponse User(params string[] permissions) =>
        new(Guid.NewGuid(), "casey", "Casey", "casey@example.test", false, [], permissions, null);

    [Fact]
    public void The_row_is_shown_to_an_account_that_manages_integrations()
    {
        var (vm, _) = Build(User(MobilePermissions.IntegrationsManage));

        vm.ShowsIntegrationActionsRow.Should().BeTrue();
    }

    [Fact]
    public void The_row_is_hidden_without_the_permission_and_without_a_user()
    {
        Build(User("devices.view")).Vm.ShowsIntegrationActionsRow.Should().BeFalse();
        Build(null).Vm.ShowsIntegrationActionsRow.Should().BeFalse();
    }

    [Fact]
    public async Task Tapping_the_row_opens_the_screen()
    {
        var (vm, navigator) = Build(User(MobilePermissions.IntegrationsManage));

        await vm.OpenIntegrationActionsAsync();

        navigator.IntegrationActionsNavigations.Should().Be(1);
    }
}
