using System.Runtime.CompilerServices;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.ViewModels;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class DeviceSheetDeepLinkTests
{
    private const string Gang1 = "switch.channels[1].isOn";
    private const string Gang2 = "switch.channels[2].isOn";

    [Fact]
    public async Task Load_with_a_pending_gang_two_preselects_gang_two_not_the_default_first_gang()
    {
        var target = new DeviceSheetTarget { PendingChannelIndex = 2 };
        var sut = BuildSut(target);

        await sut.LoadAsync(Guid.NewGuid());

        sut.CapabilityOptions.Select(option => option.Value).Should().Equal(Gang1, Gang2);
        sut.SelectedCapabilityKey.Should().Be(
            Gang2,
            "the deep link addressed gang 2, and the sheet must open on the gang the user actually tapped");
    }

    [Fact]
    public async Task Load_with_no_pending_gang_keeps_the_default_first_gang()
    {
        var target = new DeviceSheetTarget();
        var sut = BuildSut(target);

        await sut.LoadAsync(Guid.NewGuid());

        sut.Device.Should().NotBeNull("a bare-GUID deep link still loads the device");
        sut.SelectedCapabilityKey.Should().Be(Gang1);
    }

    [Fact]
    public async Task Load_consumes_the_pending_gang_so_the_next_sheet_opens_at_its_default()
    {
        var target = new DeviceSheetTarget { PendingChannelIndex = 2 };

        var deepLinked = BuildSut(target);
        await deepLinked.LoadAsync(Guid.NewGuid());
        deepLinked.SelectedCapabilityKey.Should().Be(Gang2);

        target.PendingChannelIndex.Should().BeNull("the sheet consumes the target, it does not merely read it");

        var opened = BuildSut(target);
        await opened.LoadAsync(Guid.NewGuid());
        opened.SelectedCapabilityKey.Should().Be(
            Gang1,
            "a sheet opened normally afterwards must not inherit the consumed deep link's gang");
    }

    [Fact]
    public async Task Load_with_a_pending_gang_the_device_no_longer_has_falls_back_and_still_clears()
    {
        var target = new DeviceSheetTarget { PendingChannelIndex = 9 };
        var sut = BuildSut(target);

        await sut.LoadAsync(Guid.NewGuid());

        sut.SelectedCapabilityKey.Should().Be(Gang1, "an unmatched gang index falls back to the default selection");
        target.PendingChannelIndex.Should().BeNull("an unmatched target must not survive into the next sheet");
    }

    [Fact]
    public async Task Load_never_treats_gang_index_zero_as_the_first_gang()
    {
        var target = new DeviceSheetTarget { PendingChannelIndex = 0 };
        var sut = BuildSut(target);

        await sut.LoadAsync(Guid.NewGuid());

        sut.SelectedCapabilityKey.Should().Be(Gang1, "index 0 matches no gang on a 1-based device, so it falls back");
        target.PendingChannelIndex.Should().BeNull();
    }

    [Fact]
    public async Task Load_without_a_sheet_target_dependency_is_a_silent_no_op()
    {
        var sut = BuildSut(sheetTarget: null);

        await sut.LoadAsync(Guid.NewGuid());

        sut.Device.Should().NotBeNull();
        sut.SelectedCapabilityKey.Should().Be(Gang1);
    }

    [Fact]
    public async Task Sign_out_clears_a_deep_linked_gang_so_the_next_users_sheet_opens_at_its_default()
    {
        var target = new DeviceSheetTarget { PendingChannelIndex = 2 };
        var session = new StubSessionService();
        using var coordinator = new SessionSurfaceCoordinator(session, new RecordingBabyMonitorSessions(), new FakeCameraStills(), deviceSheetTarget: target);

        session.RaiseSignedOut();
        await coordinator.Completion;

        target.PendingChannelIndex.Should().BeNull();

        var sut = BuildSut(target);
        await sut.LoadAsync(Guid.NewGuid());
        sut.SelectedCapabilityKey.Should().Be(Gang1);
    }

    [Fact]
    public async Task The_single_argument_navigation_records_no_gang()
    {
        var navigator = new FakeNavigator();
        var deviceId = Guid.NewGuid();

        await navigator.GoToDeviceAsync(deviceId);

        navigator.LastDeviceId.Should().Be(deviceId);
        navigator.LastChannelIndex.Should().BeNull("the bare-GUID path addresses the device, never a gang");
    }

    [Fact]
    public async Task The_gang_overload_carries_the_channel_index_through_the_navigation_seam()
    {
        var navigator = new FakeNavigator();
        var deviceId = Guid.NewGuid();

        await navigator.GoToDeviceAsync(deviceId, 2);

        navigator.LastDeviceId.Should().Be(deviceId);
        navigator.LastChannelIndex.Should().Be(2);
    }

    [Fact]
    public async Task A_settings_deep_link_routes_to_settings_and_carries_its_target()
    {
        var navigator = new FakeNavigator();

        await navigator.GoToSettingsAsync("quick-settings-slots");

        navigator.LastRoute.Should().Be("settings", "the tile must not land on Home");
        navigator.LastSettingsTarget.Should().Be("quick-settings-slots");
    }

    [Fact]
    public async Task An_unauthenticated_deep_link_routes_to_login_and_stacks_no_sheet_and_parks_no_gang()
    {
        var target = new DeviceSheetTarget();
        var pushes = 0;
        var logins = 0;

        await AuthGatedNavigation.NavigateAsync(
            new StubAuthGate(authenticated: false),
            pushAsync: () =>
            {
                pushes++;
                target.PendingChannelIndex = 2;
                return Task.CompletedTask;
            },
            redirectToLoginAsync: () => { logins++; return Task.CompletedTask; });

        pushes.Should().Be(0, "a device sheet must never be stacked over the login screen");
        logins.Should().Be(1);
        target.PendingChannelIndex.Should().BeNull(
            "the gang is parked only when the sheet is actually pushed, so a refused deep link leaves no residue");
    }

    [Fact]
    public async Task A_deep_link_before_the_host_exists_routes_to_login_and_stacks_no_sheet()
    {
        var pushes = 0;
        var logins = 0;

        await AuthGatedNavigation.NavigateAsync(
            gate: null,
            pushAsync: () => { pushes++; return Task.CompletedTask; },
            redirectToLoginAsync: () => { logins++; return Task.CompletedTask; });

        pushes.Should().Be(0);
        logins.Should().Be(1);
    }

    private static DeviceDetailViewModel BuildSut(DeviceSheetTarget? sheetTarget)
    {
        var apiClient = new FakeReeveApiClient
        {
            DeviceHandler = (id, _) => Task.FromResult(TwoGangSocket(id)),
            HistoryHandler = (id, _, _) => Task.FromResult(TestData.CreateHistory(id)),
        };

        return new DeviceDetailViewModel(
            apiClient,
            new FakeOfflineCacheStore(),
            new FakeNavigator(),
            new FakeDeviceUpdatesClient(),
            new ViewModeService(apiClient),
            deviceSheetTarget: sheetTarget);
    }

    private static TypedDeviceDetailResponse TwoGangSocket(Guid id)
    {
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Switch,
            [
                new CapabilityAvailability(
                    "switch.channels",
                    CapabilityKind.Channel,
                    Controllable: true,
                    "Channels",
                    ChannelLabels: [new ChannelLabel(1, "Left"), new ChannelLabel(2, "Right")]),
            ]);

        var canonicalState = new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            [Gang1] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true),
            [Gang2] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false),
        };

        return new TypedDeviceDetailResponse(
            id,
            $"source-{id:N}",
            "Kitchen socket",
            "Switch",
            "Online",
            Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            "Kitchen",
            Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"),
            "switches",
            "Switches",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            "Fresh",
            JsonSerializer.Deserialize<JsonElement>("{\"state_l1\":\"ON\"}"),
            true,
            [],
            new EffectiveDeviceAccessResponse(id, true, true, "role", null),
            [],
            [],
            descriptor,
            canonicalState);
    }

    private sealed class StubAuthGate : IAuthGate
    {
        private readonly bool authenticated;
        private bool resolved;

        public StubAuthGate(bool authenticated) => this.authenticated = authenticated;

        public async Task<bool> AwaitAuthResolvedAsync()
        {
            await Task.Yield();
            resolved = true;
            return true;
        }

        public bool IsAuthenticated => resolved && authenticated;
    }

    private sealed class StubSessionService : ISessionService
    {
        public event EventHandler? SessionChanged;

        public string BaseUrl => "https://home.example.com";

        public CurrentUserResponse? CurrentUser => null;

        public bool IsAuthenticated { get; private set; }

        public SessionStanding Standing => IsAuthenticated ? SessionStanding.SignedIn : SessionStanding.SignedOut;

        public void RaiseSignedOut()
        {
            IsAuthenticated = false;

            SessionChanged?.Invoke(this, SessionChangedEventArgs.AuthoritativeTeardown);
        }

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetBaseUrlAsync(string baseUrl, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<LoginClientResponse> LoginAsync(string userName, string password, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<LoginClientResponse> VerifyTwoFactorAsync(string challengeToken, string? totp, string? backupCode, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<CurrentUserResponse> ChangeBootstrapPasswordAsync(string currentPassword, string newPassword, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<LoginOptionsResponse> GetLoginOptionsAsync(CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyCollection<OidcProviderSummaryResponse>> GetOidcProvidersAsync(CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<LoginClientResponse> SignInWithOidcAsync(Guid providerId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<WebAuthnBeginAssertionResponse> BeginPasskeyAsync(string challengeToken, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<LoginClientResponse> CompletePasskeyAsync(string challengeToken, string assertionResponseJson, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task LogoutAsync(CancellationToken cancellationToken = default)
        {
            RaiseSignedOut();
            return Task.CompletedTask;
        }
    }
}
