using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;
using Xunit;

namespace Reeve.Mobile.Tests;

public sealed class LocationSharingControllerTests
{
    private sealed class FakeHost : ILocationReportingHost
    {
        public int StartPollingCalls { get; private set; }
        public int StopPollingCalls { get; private set; }
        public int BackgroundAccessRequests { get; private set; }
        public bool IsPolling { get; private set; }

        public void StartPolling()
        {
            StartPollingCalls++;
            IsPolling = true;
        }

        public void StopPolling()
        {
            StopPollingCalls++;
            IsPolling = false;
        }

        public void RequestBackgroundAccess() => BackgroundAccessRequests++;

        public void LoopEnded() => IsPolling = false;
    }

    private static (LocationSharingController Controller, FakeHost Host, FakeSettingsService Settings,
        FakeLocationPermissionService Permissions, RecordingBackgroundServiceCoordinator Coordinator) Build(
        bool sharingEnabled,
        bool hasFineLocation = true)
    {
        var settings = new FakeSettingsService();
        settings.SetShareLocationEnabledAsync(sharingEnabled).GetAwaiter().GetResult();
        var host = new FakeHost();
        var permissions = new FakeLocationPermissionService { HasFineLocation = hasFineLocation };
        var coordinator = new RecordingBackgroundServiceCoordinator(settings);
        return (new LocationSharingController(settings, permissions, host, coordinator), host, settings, permissions, coordinator);
    }

    [Fact]
    public async Task Still_starts_the_poll_loop_without_the_permission_so_the_app_can_ask_for_it()
    {
        var (controller, host, _, _, _) = Build(sharingEnabled: true, hasFineLocation: false);

        await controller.ApplyAsync(CancellationToken.None);

        host.StartPollingCalls.Should().Be(
            1,
            "the loop is what REQUESTS the permission and it degrades quietly on a refusal — gating it too would "
            + "mean the app could never obtain location at all");
    }

    [Fact]
    public async Task Never_asks_for_background_access_before_foreground_location_is_held()
    {
        var (controller, host, _, _, _) = Build(sharingEnabled: true, hasFineLocation: false);

        await controller.ApplyAsync(CancellationToken.None);

        host.BackgroundAccessRequests.Should().Be(0, "Android 11+ refuses \"Allow all the time\" before the foreground grant");
    }

    [Fact]
    public async Task Asks_for_background_access_on_a_later_apply_once_the_grant_lands()
    {
        var (controller, host, _, permissions, _) = Build(sharingEnabled: true, hasFineLocation: false);
        await controller.ApplyAsync(CancellationToken.None);

        permissions.HasFineLocation = true;
        await controller.ApplyAsync(CancellationToken.None);
        await controller.ApplyAsync(CancellationToken.None);

        host.BackgroundAccessRequests.Should().Be(1, "the grant lands after the first apply, and one prompt is enough");
        host.StartPollingCalls.Should().Be(1, "the loop was already running and must not be restarted");
    }

    [Fact]
    public async Task A_loop_ended_by_a_refused_prompt_starts_again_once_the_grant_lands()
    {
        var (controller, host, _, permissions, _) = Build(sharingEnabled: true, hasFineLocation: false);
        await controller.ApplyAsync(CancellationToken.None);
        host.LoopEnded();

        await controller.ApplyAsync(CancellationToken.None);
        host.StartPollingCalls.Should().Be(1, "without the grant a restart would only prompt again on every resume");

        permissions.HasFineLocation = true;
        await controller.ApplyAsync(CancellationToken.None);

        host.StartPollingCalls.Should().Be(2);
        host.IsPolling.Should().BeTrue("the notice says the phone is sharing, so the loop must be reporting");
    }

    [Fact]
    public async Task Never_starts_reporting_or_asks_anything_when_sharing_is_disabled()
    {
        var (controller, host, _, permissions, _) = Build(sharingEnabled: false);

        await controller.ApplyAsync(CancellationToken.None);

        host.StartPollingCalls.Should().Be(0, "a phone that has withdrawn consent must not report at all");
        host.BackgroundAccessRequests.Should().Be(0);
        permissions.FineChecks.Should().Be(0, "consent is the OUTER gate — a withdrawn switch settles it alone");
    }

    [Fact]
    public async Task A_fresh_controller_stops_the_poll_loop_when_sharing_is_disabled()
    {
        var (controller, host, _, _, _) = Build(sharingEnabled: false);

        await controller.ApplyAsync(CancellationToken.None);
        await controller.ApplyAsync(CancellationToken.None);

        host.StopPollingCalls.Should().Be(1, "the first withdrawn apply stops unconditionally, later ones are no-ops");
    }

    [Fact]
    public async Task Withdrawing_consent_stops_polling_and_tells_the_coordinator_after_persisting()
    {
        var (controller, host, _, _, coordinator) = Build(sharingEnabled: true);
        await controller.ApplyAsync(CancellationToken.None);

        await controller.SetSharingEnabledAsync(false, CancellationToken.None);

        host.IsPolling.Should().BeFalse();
        coordinator.Seen[^1].ShareLocation.Should().BeFalse(
            "the coordinator reads the store, so it must see the withdrawal or the tile outlives consent");
    }

    [Fact]
    public async Task Re_enabling_starts_polling_again_and_tells_the_coordinator()
    {
        var (controller, host, _, _, coordinator) = Build(sharingEnabled: false);
        await controller.ApplyAsync(CancellationToken.None);

        await controller.SetSharingEnabledAsync(true, CancellationToken.None);

        host.IsPolling.Should().BeTrue();
        coordinator.Seen[^1].ShareLocation.Should().BeTrue();
    }

    [Fact]
    public async Task Every_apply_reaches_the_coordinator_so_a_later_grant_is_picked_up()
    {
        var (controller, _, _, _, coordinator) = Build(sharingEnabled: true, hasFineLocation: false);

        await controller.ApplyAsync(CancellationToken.None);
        await controller.ApplyAsync(CancellationToken.None);

        coordinator.Applies.Should().Be(2, "the grant arrives between applies and only the coordinator re-checks it");
    }

    [Fact]
    public async Task Applying_twice_does_not_start_polling_twice()
    {
        var (controller, host, _, _, _) = Build(sharingEnabled: true);

        await controller.ApplyAsync(CancellationToken.None);
        await controller.ApplyAsync(CancellationToken.None);

        host.StartPollingCalls.Should().Be(1, "Apply is called on every resume and must be idempotent");
    }
}
