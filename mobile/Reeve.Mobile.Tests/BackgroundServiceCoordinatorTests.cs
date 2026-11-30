using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class BackgroundServiceCoordinatorTests
{
    private static async Task<(BackgroundServiceCoordinator Sut, RecordingBackgroundServiceHost Host, FakeSettingsService Settings,
        FakeLocationPermissionService Permission, FakeSessionService Session)> Build(
        bool share, bool notify, bool permitted = true, bool signedIn = true, FakeBabyMonitorActivity? babyMonitor = null)
    {
        var settings = new FakeSettingsService();
        await settings.SetShareLocationEnabledAsync(share);
        await settings.SetNotifyWhenClosedEnabledAsync(notify);
        var permission = new FakeLocationPermissionService { HasFineLocation = permitted };
        var session = new FakeSessionService { IsAuthenticated = signedIn };
        var host = new RecordingBackgroundServiceHost();
        return (new BackgroundServiceCoordinator(settings, permission, session, host, babyMonitor ?? new FakeBabyMonitorActivity()), host, settings, permission, session);
    }

    [Theory]
    [InlineData(true, true, BackgroundJobs.Location | BackgroundJobs.Delivery)]
    [InlineData(true, false, BackgroundJobs.Location)]
    [InlineData(false, true, BackgroundJobs.Delivery)]
    public async Task Applies_exactly_the_jobs_the_two_switches_justify(bool share, bool notify, BackgroundJobs expected)
    {
        var (sut, host, _, _, _) = await Build(share, notify);

        await sut.ApplyAsync(default);

        host.Applied.Should().Equal([expected], "one call carries both jobs — two calls would be two services racing one tile");
    }

    [Fact]
    public async Task Nothing_justified_and_nothing_running_touches_nothing()
    {
        var (sut, host, _, _, _) = await Build(share: false, notify: false);

        await sut.ApplyAsync(default);

        host.Attempts.Should().Be(0, "a stop for a service that is not running would create one just to end it");
    }

    [Fact]
    public async Task A_stop_right_after_a_start_is_sent_even_before_the_service_runs()
    {
        var (sut, host, settings, _, _) = await Build(share: false, notify: true);
        host.StartsLag = true;
        await sut.ApplyAsync(default);

        await settings.SetNotifyWhenClosedEnabledAsync(false);
        await sut.ApplyAsync(default);

        host.Current.Should().Be(BackgroundJobs.None, "the queued start would otherwise hold a tile the user just turned off");
    }

    [Fact]
    public async Task A_fresh_coordinator_stops_a_service_this_process_is_running()
    {
        var (sut, host, _, _, _) = await Build(share: false, notify: false);
        host.Running = BackgroundJobs.Delivery;

        await sut.ApplyAsync(default);

        host.Current.Should().Be(BackgroundJobs.None, "the coordinator's memory is not the service's state");
    }

    [Fact]
    public async Task An_unchanged_set_does_not_reach_the_host_again()
    {
        var (sut, host, _, _, _) = await Build(share: true, notify: true);

        await sut.ApplyAsync(default);
        await sut.ApplyAsync(default);
        await sut.ApplyAsync(default);

        host.Attempts.Should().Be(1, "ApplyAsync runs on every resume; re-posting the tile each time is visible churn");
    }

    [Fact]
    public async Task A_job_the_service_dropped_by_itself_is_sent_again_on_the_next_apply()
    {
        var (sut, host, _, _, _) = await Build(share: false, notify: true);
        await sut.ApplyAsync(default);

        host.Running = BackgroundJobs.None;
        await sut.ApplyAsync(default);

        host.Applied.Should().Equal([BackgroundJobs.Delivery, BackgroundJobs.Delivery],
            "a service that refused its StartForeground is gone, and a latch would never notice");
    }

    [Fact]
    public async Task A_refused_start_is_retried_on_the_next_apply()
    {
        var (sut, host, _, _, _) = await Build(share: false, notify: true);
        host.FailNext = true;

        await sut.ApplyAsync(default);
        await sut.ApplyAsync(default);

        host.Attempts.Should().Be(2);
        host.Current.Should().Be(BackgroundJobs.Delivery, "a refusal latched as done leaves the switch on over a silent phone");
    }

    [Fact]
    public async Task Location_needs_the_grant_and_joins_the_set_once_it_lands()
    {
        var (sut, host, _, permission, _) = await Build(share: true, notify: false, permitted: false);

        await sut.ApplyAsync(default);
        host.Running.Should().Be(BackgroundJobs.None, "a location-typed start without the grant throws and kills the process");

        permission.HasFineLocation = true;
        await sut.ApplyAsync(default);

        host.Current.Should().Be(BackgroundJobs.Location);
    }

    [Fact]
    public async Task Location_consent_withdrawn_is_settled_without_asking_for_the_permission()
    {
        var (sut, _, _, permission, _) = await Build(share: false, notify: true);

        await sut.ApplyAsync(default);

        permission.FineChecks.Should().Be(0);
    }

    [Fact]
    public async Task A_signed_out_phone_runs_no_job_and_a_sign_in_adds_both()
    {
        var (sut, host, _, _, session) = await Build(share: true, notify: true, signedIn: false);

        await sut.ApplyAsync(default);
        host.Running.Should().Be(BackgroundJobs.None,
            "signed out, nothing is reported or delivered, so a tile claiming either would be false");

        session.IsAuthenticated = true;
        session.RaiseSessionChanged();

        host.Current.Should().Be(BackgroundJobs.Location | BackgroundJobs.Delivery,
            "a sign-in touches neither switch, so the session event must re-apply");
    }

    [Fact]
    public async Task A_sign_out_stops_the_service()
    {
        var (sut, host, _, _, session) = await Build(share: true, notify: true);
        await sut.ApplyAsync(default);

        await session.LogoutAsync();

        host.Current.Should().Be(BackgroundJobs.None);
    }

    [Fact]
    public async Task The_two_consents_stay_independent()
    {
        var (sut, host, settings, _, _) = await Build(share: true, notify: true);
        await sut.ApplyAsync(default);

        await settings.SetNotifyWhenClosedEnabledAsync(false);
        await sut.ApplyAsync(default);
        host.Current.Should().Be(BackgroundJobs.Location, "turning alerts off must not stop location sharing");

        await settings.SetNotifyWhenClosedEnabledAsync(true);
        await settings.SetShareLocationEnabledAsync(false);
        await sut.ApplyAsync(default);
        host.Current.Should().Be(BackgroundJobs.Delivery, "withdrawing location must not stop alerts");
    }

    [Fact]
    public async Task An_unreadable_preference_leaves_the_running_service_alone()
    {
        var (sut, host, settings, _, _) = await Build(share: true, notify: true);
        await sut.ApplyAsync(default);

        settings.FailNotifyWhenClosedRead = true;
        await sut.ApplyAsync(default);

        host.Applied.Should().Equal([BackgroundJobs.Location | BackgroundJobs.Delivery]);
    }

    [Fact]
    public async Task Disposing_stops_listening_for_session_changes()
    {
        var (sut, host, _, _, session) = await Build(share: false, notify: true, signedIn: false);
        await sut.ApplyAsync(default);

        sut.Dispose();
        session.IsAuthenticated = true;
        session.RaiseSessionChanged();

        host.Attempts.Should().Be(0, "nothing was justified before, and a disposed coordinator must not start anything");
    }
    [Fact]
    public async Task A_live_baby_monitor_session_keeps_its_job_even_when_signed_out()
    {
        var monitor = new FakeBabyMonitorActivity { HasLiveSessions = true };
        var (sut, host, _, _, _) = await Build(share: true, notify: true, signedIn: false, babyMonitor: monitor);

        await sut.ApplyAsync(default);

        host.Current.Should().Be(BackgroundJobs.BabyMonitor, "the session cookie can lapse at night; the alarm process must not");
    }

    [Fact]
    public async Task A_sign_out_drops_location_and_delivery_but_not_a_running_baby_monitor()
    {
        var monitor = new FakeBabyMonitorActivity { HasLiveSessions = true };
        var (sut, host, _, _, session) = await Build(share: true, notify: true, babyMonitor: monitor);
        await sut.ApplyAsync(default);
        host.Current.Should().Be(BackgroundJobs.Location | BackgroundJobs.Delivery | BackgroundJobs.BabyMonitor);

        await session.LogoutAsync();

        host.Current.Should().Be(BackgroundJobs.BabyMonitor);
    }

    [Fact]
    public async Task Without_a_live_session_the_baby_monitor_job_is_not_asked_for()
    {
        var (sut, host, _, _, _) = await Build(share: false, notify: true, babyMonitor: new FakeBabyMonitorActivity());

        await sut.ApplyAsync(default);

        host.Current.Should().Be(BackgroundJobs.Delivery);
    }

    [Fact]
    public async Task The_baby_monitor_changing_applies_the_set_once_and_disposing_stops_listening()
    {
        var monitor = new FakeBabyMonitorActivity();
        var (sut, host, _, _, _) = await Build(share: false, notify: false, babyMonitor: monitor);

        monitor.HasLiveSessions = true;
        monitor.RaiseChanged();
        host.Applied.Should().Equal([BackgroundJobs.BabyMonitor]);

        monitor.HasLiveSessions = false;
        monitor.RaiseChanged();
        host.Current.Should().Be(BackgroundJobs.None);

        sut.Dispose();
        monitor.HasLiveSessions = true;
        monitor.RaiseChanged();
        host.Attempts.Should().Be(2);
    }
}
