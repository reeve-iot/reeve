using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class EcosystemsSettingsEntryTests
{
    private static CurrentUserResponse User(IReadOnlyCollection<string> permissions, ClientFeatureFlags? features) =>
        new(Guid.NewGuid(), "casey", "Casey", "casey@example.test", false, [], permissions, features);

    private static (SettingsViewModel Vm, FakeNavigator Navigator) Build(CurrentUserResponse? user)
    {
        var navigator = new FakeNavigator();
        var session = new FakeSessionService { CurrentUser = user };
        var vm = new SettingsViewModel(
            new FakeReeveApiClient(),
            new FakeDialogService(),
            new FakeGeolocationService(),
            new FakeSettingsService(),
            new FakeBiometricAuthenticator(),
            new FakeOnboardingApiClient(),
            new FakeAppVersionProvider(), new RecordingBabyMonitorSessions(),
            session,
            null,
            null,
            null,
            navigator);

        return (vm, navigator);
    }

    [Fact]
    public void The_row_is_shown_when_the_user_holds_the_permission_and_the_deployment_advertises_the_bridge()
    {
        var (vm, _) = Build(User([MobilePermissions.IntegrationsManage], new ClientFeatureFlags(true)));

        vm.ShowsEcosystemsRow.Should().BeTrue();
    }

    [Fact]
    public void The_row_is_hidden_when_the_deployment_says_the_sidecar_is_not_there()
    {
        var (vm, _) = Build(User([MobilePermissions.IntegrationsManage], new ClientFeatureFlags(false)));

        vm.ShowsEcosystemsRow.Should().BeFalse();
    }

    [Fact]
    public void The_gate_is_decided_in_the_constructor_so_the_row_cannot_pop_in_after_a_network_round_trip()
    {
        var (vm, _) = Build(User([MobilePermissions.IntegrationsManage], new ClientFeatureFlags(true)));

        vm.ShowsEcosystemsRow.Should().BeTrue("no InitializeAsync has run in this test");
    }

    [Fact]
    public async Task Tapping_the_row_routes_to_the_wizard()
    {
        var (vm, navigator) = Build(User([MobilePermissions.IntegrationsManage], new ClientFeatureFlags(true)));

        await vm.OpenEcosystemsAsync();

        navigator.LastRoute.Should().Be("ecosystems");
        navigator.EcosystemsNavigations.Should().Be(1);
    }

    [Fact]
    public async Task The_row_is_a_silent_no_op_when_the_optional_navigator_is_absent()
    {
        var vm = new SettingsViewModel(
            new FakeReeveApiClient(),
            new FakeDialogService(),
            new FakeGeolocationService(),
            new FakeSettingsService(),
            new FakeBiometricAuthenticator(),
            new FakeOnboardingApiClient(),
            new FakeAppVersionProvider(), new RecordingBabyMonitorSessions());

        await vm.Invoking(v => v.OpenEcosystemsAsync()).Should().NotThrowAsync();
    }

    [Fact]
    public void No_role_name_decides_the_rows_visibility()
    {
        var namedOnly = new SettingsViewModel(
            new FakeReeveApiClient(),
            new FakeDialogService(),
            new FakeGeolocationService(),
            new FakeSettingsService(),
            new FakeBiometricAuthenticator(),
            new FakeOnboardingApiClient(),
            new FakeAppVersionProvider(), new RecordingBabyMonitorSessions(),
            new FakeSessionService
            {
                CurrentUser = new CurrentUserResponse(
                    Guid.NewGuid(), "root", "Root", "root@example.test", false, ["Administrator"], [], new ClientFeatureFlags(true)),
            });

        namedOnly.ShowsEcosystemsRow.Should().BeFalse("the gate is the permission code, never the role name");
    }
}
