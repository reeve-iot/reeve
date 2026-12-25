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
    }

    private sealed class Harness
    {
        public Harness(bool? choice, bool hasFineLocation = true, bool signedIn = true, bool acceptsDisclosure = true)
        {
            Settings.ShareLocationChoice = choice;
            Permissions.HasFineLocation = hasFineLocation;
            Session.IsAuthenticated = signedIn;
            Dialogs.DisplayConfirmHandler = (_, _, _, _) => Task.FromResult(acceptsDisclosure);
            Coordinator = new RecordingBackgroundServiceCoordinator(Settings);
            Controller = new LocationSharingController(Settings, Permissions, Host, Coordinator, Session, Dialogs);
        }

        public FakeSettingsService Settings { get; } = new();
        public FakeLocationPermissionService Permissions { get; } = new();
        public FakeHost Host { get; } = new();
        public FakeSessionService Session { get; } = new();
        public FakeDialogService Dialogs { get; } = new();
        public RecordingBackgroundServiceCoordinator Coordinator { get; }
        public LocationSharingController Controller { get; }

        public Task ApplyAsync() => Controller.ApplyAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Asks_nothing_and_reads_no_location_before_the_user_signs_in()
    {
        var h = new Harness(choice: null, signedIn: false);

        await h.ApplyAsync();

        h.Dialogs.Confirms.Should().BeEmpty();
        h.Permissions.Requests.Should().Be(0);
        h.Host.StartPollingCalls.Should().Be(0);
        h.Settings.ShareLocationChoice.Should().BeNull("the question is still open after the sign-in");
    }

    [Fact]
    public async Task Explains_the_use_of_location_before_android_asks_for_the_permission()
    {
        var h = new Harness(choice: null, hasFineLocation: false);
        var explainedFirst = false;
        h.Permissions.RequestHandler = () =>
        {
            explainedFirst = h.Dialogs.Confirms.Count == 1;
            return Task.FromResult(true);
        };

        await h.ApplyAsync();

        explainedFirst.Should().BeTrue();
        h.Settings.ShareLocationChoice.Should().BeTrue();
        h.Host.IsPolling.Should().BeTrue();
    }

    [Fact]
    public async Task Signing_in_opens_the_question()
    {
        var h = new Harness(choice: null, signedIn: false);
        await h.ApplyAsync();

        h.Session.IsAuthenticated = true;
        h.Session.RaiseSessionChanged();

        h.Dialogs.Confirms.Should().ContainSingle();
        h.Host.IsPolling.Should().BeTrue();
    }

    [Fact]
    public async Task Declining_the_explanation_leaves_sharing_off_and_is_not_asked_again()
    {
        var h = new Harness(choice: null, hasFineLocation: false, acceptsDisclosure: false);

        await h.ApplyAsync();
        await h.ApplyAsync();

        h.Dialogs.Confirms.Should().ContainSingle();
        h.Permissions.Requests.Should().Be(0);
        h.Settings.ShareLocationChoice.Should().BeFalse();
        h.Host.StartPollingCalls.Should().Be(0);
    }

    [Fact]
    public async Task Refusing_the_android_permission_turns_sharing_off()
    {
        var h = new Harness(choice: false, hasFineLocation: false);
        h.Permissions.RequestHandler = () => Task.FromResult(false);

        var enabled = await h.Controller.SetSharingEnabledAsync(true, CancellationToken.None);

        enabled.Should().BeFalse();
        h.Settings.ShareLocationChoice.Should().BeFalse();
        h.Host.StartPollingCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_resume_while_the_question_is_open_does_not_ask_a_second_time()
    {
        var h = new Harness(choice: null, hasFineLocation: false);
        var answer = new TaskCompletionSource<bool>();
        h.Permissions.RequestHandler = () => answer.Task;

        var first = h.ApplyAsync();
        await h.ApplyAsync();
        answer.SetResult(true);
        await first;

        h.Dialogs.Confirms.Should().ContainSingle();
        h.Permissions.Requests.Should().Be(1);
        h.Host.IsPolling.Should().BeTrue();
    }

    [Fact]
    public async Task A_permission_taken_away_in_android_settings_stops_reporting_without_a_prompt_and_resumes_with_the_grant()
    {
        var h = new Harness(choice: true, hasFineLocation: false);

        await h.ApplyAsync();
        h.Host.StartPollingCalls.Should().Be(0);
        h.Dialogs.Confirms.Should().BeEmpty();
        h.Permissions.Requests.Should().Be(0);

        h.Permissions.HasFineLocation = true;
        await h.ApplyAsync();

        h.Host.IsPolling.Should().BeTrue();
    }

    [Fact]
    public async Task Never_starts_reporting_or_asks_anything_when_sharing_is_disabled()
    {
        var h = new Harness(choice: false);

        await h.ApplyAsync();

        h.Host.StartPollingCalls.Should().Be(0, "a phone that has withdrawn consent must not report at all");
        h.Permissions.FineChecks.Should().Be(0, "consent is the OUTER gate — a withdrawn switch settles it alone");
        h.Dialogs.Confirms.Should().BeEmpty();
    }

    [Fact]
    public async Task A_fresh_controller_stops_the_poll_loop_when_sharing_is_disabled()
    {
        var h = new Harness(choice: false);

        await h.ApplyAsync();
        await h.ApplyAsync();

        h.Host.StopPollingCalls.Should().Be(1, "the first withdrawn apply stops unconditionally, later ones are no-ops");
    }

    [Fact]
    public async Task Withdrawing_consent_stops_polling_and_tells_the_coordinator_after_persisting()
    {
        var h = new Harness(choice: true);
        await h.ApplyAsync();

        await h.Controller.SetSharingEnabledAsync(false, CancellationToken.None);

        h.Host.IsPolling.Should().BeFalse();
        h.Dialogs.Confirms.Should().BeEmpty();
        h.Coordinator.Seen[^1].ShareLocation.Should().BeFalse(
            "the coordinator reads the store, so it must see the withdrawal or the tile outlives consent");
    }

    [Fact]
    public async Task Turning_sharing_on_explains_it_and_starts_polling_and_tells_the_coordinator()
    {
        var h = new Harness(choice: false);
        await h.ApplyAsync();

        var enabled = await h.Controller.SetSharingEnabledAsync(true, CancellationToken.None);

        enabled.Should().BeTrue();
        h.Dialogs.Confirms.Should().ContainSingle();
        h.Host.IsPolling.Should().BeTrue();
        h.Coordinator.Seen[^1].ShareLocation.Should().BeTrue();
    }

    [Fact]
    public async Task Every_apply_reaches_the_coordinator_so_a_later_grant_is_picked_up()
    {
        var h = new Harness(choice: true, hasFineLocation: false);

        await h.ApplyAsync();
        await h.ApplyAsync();

        h.Coordinator.Applies.Should().Be(2, "the grant arrives between applies and only the coordinator re-checks it");
    }

    [Fact]
    public async Task Applying_twice_does_not_start_polling_twice()
    {
        var h = new Harness(choice: true);

        await h.ApplyAsync();
        await h.ApplyAsync();

        h.Host.StartPollingCalls.Should().Be(1, "Apply is called on every resume and must be idempotent");
    }
}
