using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using static Reeve.Mobile.Tests.SystemControlsFeedFixtures;

namespace Reeve.Mobile.Tests;

public sealed class SystemControlsFeedTests
{
    private static readonly DateTimeOffset Start = new(2026, 7, 25, 9, 0, 0, TimeSpan.Zero);

    private static TypedDeviceSummaryResponse OneGangOutlet(int index) =>
        Device(
            OutletId,
            "outlet",
            DeviceType.Outlet,
            [Cap("outlet.channels", CapabilityKind.Channel, channelLabels: [new ChannelLabel(index, "Remaining")])],
            [($"outlet.channels[{index}].isOn", Toggle(false))],
            friendlyName: "Server socket",
            roomName: "Study");

    [Fact]
    public async Task LoadAllAsync_signed_out_emits_one_catalogue_placeholder_and_never_calls_the_api()
    {
        using var h = new Harness(Light());
        h.Session.IsAuthenticated = false;

        var catalogue = await h.Feed.LoadAllAsync();

        catalogue.Should().ContainSingle();
        var placeholder = catalogue[0];
        placeholder.ControlId.Should().Be(SystemControlsFeed.SignedOutControlId);
        placeholder.Title.Should().Be(SessionSurfaceCoordinator.SignedOutMessage);
        placeholder.Subtitle.Should().Be(SessionSurfaceCoordinator.SignedOutMessage);
        placeholder.StatusText.Should().BeNull();
        placeholder.TemplateKind.Should().Be(SystemControlTemplateKind.None);
        placeholder.AuthRequired.Should().BeTrue();

        h.DeviceListReads.Should().Be(0, "a 401 reaching OnError is exactly the bug this guards against");
        h.HomeReads.Should().Be(0);
    }

    [Fact]
    public async Task Subscribe_signed_out_emits_a_disabled_placeholder_per_requested_control_and_never_calls_the_api()
    {
        using var h = new Harness(TwoGangOutlet());
        h.Session.IsAuthenticated = false;

        var ids = new[] { GangControlId(OutletId, 1), GangControlId(OutletId, 2) };
        using var subscription = h.Subscribe(ids);
        await subscription.DrainAsync();

        h.Sink.BatchCount.Should().Be(1);
        h.Sink.LastBatch.Select(d => d.ControlId).Should().BeEquivalentTo(ids);
        h.Sink.LastBatch.Should().NotBeEmpty().And.OnlyContain(d =>
            d.Status == SystemControlStatus.Disabled &&
            d.StatusText == SessionSurfaceCoordinator.SignedOutMessage &&
            d.AuthRequired);

        h.DeviceListReads.Should().Be(0);
        h.Updates.StartCalls.Should().Be(0, "a signed-out panel must not open a hub connection either");
        h.Session.InitializeCalls.Should().Be(
            1, "the negative read is only believed AFTER the cold-process rehydration has had its chance");
    }

    [Fact]
    public async Task LoadAllAsync_rehydrates_the_session_before_believing_a_negative_read()
    {
        using var h = new Harness(Light());
        h.Session.IsAuthenticated = false;
        h.Session.OnInitialize = () => h.Session.IsAuthenticated = true;

        var catalogue = await h.Feed.LoadAllAsync();

        h.Session.InitializeCalls.Should().Be(1);
        catalogue.Select(d => d.ControlId).Should().BeEquivalentTo(
            new[] { LightId.ToString() },
            "the cookie was live all along — the picker must offer the household, not the placeholder");
        catalogue.Should().NotContain(d => d.ControlId == SystemControlsFeed.SignedOutControlId);
    }

    [Fact]
    public async Task LoadAllAsync_still_emits_the_catalogue_placeholder_when_the_rehydration_finds_no_session()
    {
        using var h = new Harness(Light());
        h.Session.IsAuthenticated = false;
        h.Session.OnInitialize = () => throw new HttpRequestException("no network on this cold boot");

        var catalogue = await h.Feed.LoadAllAsync();

        h.Session.InitializeCalls.Should().Be(1);
        catalogue.Should().ContainSingle().Which.ControlId.Should().Be(SystemControlsFeed.SignedOutControlId);
        h.DeviceListReads.Should().Be(
            0, "a failed rehydration is still the fail-safe signed-out answer, decided before any API call");
    }

    [Fact]
    public async Task Subscribe_rehydrates_the_session_before_publishing_the_signed_out_placeholders()
    {
        using var h = new Harness(TwoGangOutlet());
        h.Session.IsAuthenticated = false;
        h.Session.OnInitialize = () => h.Session.IsAuthenticated = true;

        var ids = new[] { GangControlId(OutletId, 1), GangControlId(OutletId, 2) };
        using var subscription = h.Subscribe(ids);
        await subscription.DrainAsync();

        h.Session.InitializeCalls.Should().Be(1);
        h.Sink.BatchCount.Should().Be(1);
        h.Sink.LastBatch.Select(d => d.ControlId).Should().BeEquivalentTo(ids);
        h.Sink.LastBatch.Should().NotContain(
            d => d.StatusText == SessionSurfaceCoordinator.SignedOutMessage,
            "the stateful publisher is long-lived and its signed-out branch has no self-heal: EmitInitialAsync is " +
            "only ever re-driven by PublishSignedInAsync, which needs a SessionChanged this process never raises");
        h.Updates.StartCalls.Should().Be(1, "a rehydrated session is a live session — the hub must come up");
    }

    [Fact]
    public async Task An_initial_snapshot_overwrites_every_requested_id_the_current_session_cannot_resolve()
    {
        using var h = new Harness(Light());
        var previousUsersLamp = Guid.NewGuid().ToString();
        var previousUsersBoiler = Guid.NewGuid().ToString();

        using var subscription = h.Subscribe(previousUsersLamp, previousUsersBoiler);
        await subscription.DrainAsync();

        h.Sink.BatchCount.Should().Be(1);
        h.Sink.LastBatch.Select(d => d.ControlId).Should().BeEquivalentTo(
            new[] { previousUsersLamp, previousUsersBoiler },
            "an id that resolves to nothing must still be PUBLISHED — that emission is what evicts SystemUI's copy");

        h.Sink.LastBatch.Should().NotBeEmpty().And.OnlyContain(d =>
            d.Title == SystemControlsFeed.UnavailableControlMessage &&
            d.StatusText == SystemControlsFeed.UnavailableControlMessage &&
            d.Subtitle == string.Empty &&
            d.Structure == null &&
            d.Zone == null &&
            d.TemplateKind == SystemControlTemplateKind.None);

        h.Sink.LastBatch.Should().NotContain(
            d => d.Title == SessionSurfaceCoordinator.SignedOutMessage,
            "this user IS signed in; telling them to sign in would be the wrong lie for the placeholder to tell");
    }

    [Fact]
    public async Task A_resolved_control_and_an_unresolvable_one_are_delivered_in_the_same_frame()
    {
        using var h = new Harness(Light());
        var stranger = Guid.NewGuid().ToString();

        using var subscription = h.Subscribe(LightId.ToString(), stranger);
        await subscription.DrainAsync();

        h.Sink.LastBatch.Should().HaveCount(2);
        h.Sink.LastBatch.Should().ContainSingle(d =>
            d.ControlId == LightId.ToString() && d.TemplateKind != SystemControlTemplateKind.None);
        h.Sink.LastBatch.Should().ContainSingle(d =>
            d.ControlId == stranger && d.Title == SystemControlsFeed.UnavailableControlMessage);
    }

    [Fact]
    public async Task A_transient_failure_on_panel_open_keeps_the_subscription_alive_with_an_offline_frame()
    {
        using var h = new Harness(Light(isOn: true));

        using var warm = h.Subscribe(LightId.ToString());
        await warm.DrainAsync();

        var sink = new RecordingControlsSink();
        h.Api.DevicesHandler = _ => throw new HttpRequestException("the phone walked off the home LAN");
        h.Updates.UnbrokenStream = null;
        h.Clock.Advance(DeviceList.CurrentWithoutStream);
        using var flaky = h.Feed.Subscribe([LightId.ToString()], sink.OnNext, sink.OnError);
        await flaky.DrainAsync();

        sink.Errors.Should().BeEmpty(
            "FailNow is terminal by construction — AOSP's StatefulControlSubscriber.cancel() early-returns after " +
            "an error, so SystemUI never re-subscribes and the panel entry stays broken until the user closes and " +
            "reopens Device Controls");
        flaky.IsCancelled.Should().BeFalse();

        var offline = sink.LastBatch.Should().ContainSingle().Subject;
        offline.Status.Should().Be(SystemControlStatus.Error);
        offline.StatusText.Should().Be(SystemControlsFeed.OfflineStatusMessage);
        offline.Title.Should().NotBe(
            SessionSurfaceCoordinator.SignedOutMessage, "this user is signed in — the plate would be a lie");

        h.Api.DevicesHandler = _ =>
            Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([Light(isOn: false)]);
        h.Updates.ReplaceStream();
        h.Updates.RaiseDeviceStateChanged(StateEvent(
            Light(isOn: false),
            State(("light.isOn", Toggle(false)), ("light.brightness", Number(40)))));
        await flaky.DrainAsync();

        sink.BatchCount.Should().Be(2);
        sink.LastBatch[0].IsOn.Should().BeFalse();
        sink.LastBatch[0].Status.Should().NotBe(SystemControlStatus.Error);
    }

    [Fact]
    public async Task LoadAllAsync_publishes_every_gang_and_marks_the_structure_so_google_home_cannot_be_confused_for_reeve()
    {
        using var h = new Harness(Light(), TwoGangOutlet());

        var catalogue = await h.Feed.LoadAllAsync();

        catalogue.Select(d => d.ControlId).Should().BeEquivalentTo(
            new[] { LightId.ToString(), GangControlId(OutletId, 1), GangControlId(OutletId, 2) });
        catalogue.Should().NotBeEmpty().And.OnlyContain(d => d.Structure == HouseName + " (Reeve)");
    }

    [Fact]
    public async Task LoadAllAsync_survives_a_failed_home_read_by_omitting_the_structure_and_still_publishing()
    {
        using var h = new Harness(Light());
        h.Api.GetHomeHandler = _ => throw new HttpRequestException("home is 403 for this member");

        var catalogue = await h.Feed.LoadAllAsync();

        catalogue.Should().ContainSingle("a failed GET /api/home never withholds a control");
        catalogue[0].Structure.Should().BeNull("the structure is omitted, never fabricated");
    }

    [Fact]
    public async Task Subscribe_emits_the_initial_snapshot_then_re_projects_only_the_affected_device()
    {
        using var h = new Harness(Light(isOn: true), TwoGangOutlet());
        using var subscription = h.Subscribe(
            LightId.ToString(), GangControlId(OutletId, 1), GangControlId(OutletId, 2));
        await subscription.DrainAsync();

        h.Sink.BatchCount.Should().Be(1);
        h.Sink.LastBatch.Should().HaveCount(3);

        h.Updates.RaiseDeviceStateChanged(StateEvent(
            Light(),
            State(("light.isOn", Toggle(false)), ("light.brightness", Number(40)))));
        await subscription.DrainAsync();

        h.Sink.BatchCount.Should().Be(2);
        h.Sink.LastBatch.Should().ContainSingle("only the affected device is re-projected, never the household");
        h.Sink.LastBatch[0].ControlId.Should().Be(LightId.ToString());
        h.Sink.LastBatch[0].IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task Subscribe_starts_the_updates_client_once_and_never_stops_it()
    {
        using var h = new Harness(Light());

        using var first = h.Subscribe(LightId.ToString());
        await first.DrainAsync();
        var second = h.Feed.Subscribe([LightId.ToString()], _ => { }, _ => { });
        await second.DrainAsync();

        h.Updates.StartCalls.Should().Be(1, "StartAsync is idempotent");

        second.Dispose();
        first.Dispose();
        h.Feed.Dispose();

        h.Updates.StopCalls.Should().Be(
            0,
            "the updates client is an app-wide singleton and AppLifecycleManager owns stopping it — " +
            "StopAsync here would kill realtime for the whole app when SystemUI closes the panel");
    }

    [Fact]
    public async Task Subscribe_reports_a_non_transient_failure_through_onError()
    {
        using var h = new Harness(Light());
        h.Api.DevicesHandler = _ => throw new InvalidOperationException("the catalogue contract is broken");

        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();

        h.Sink.Errors.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>();
        h.Sink.BatchCount.Should().Be(0);
    }

    [Fact]
    public async Task Every_emission_passes_through_one_serialising_pump_so_OnNext_can_never_interleave()
    {
        const int Pushes = 40;

        using var h = new Harness(Light());
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var allWorkersPushing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Sink.Entered = entered;
        h.Sink.Hold = gate.Task;

        var pushing = Task.Run(() => Parallel.For(0, Pushes, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            if (Interlocked.Increment(ref started) == 2)
            {
                allWorkersPushing.TrySetResult();
            }

            h.Updates.RaiseDeviceStateChanged(StateEvent(
                Light(),
                State(("light.isOn", Toggle(i % 2 == 0)), ("light.brightness", Number(40)))));
        }));

        try
        {
            (await Task.WhenAny(entered.Task, Task.Delay(TimeSpan.FromSeconds(10)))).Should().BeSameAs(entered.Task);
            (await Task.WhenAny(allWorkersPushing.Task, Task.Delay(TimeSpan.FromSeconds(10))))
                .Should().BeSameAs(allWorkersPushing.Task);
        }
        finally
        {
            gate.TrySetResult();
        }

        await pushing.WaitAsync(TimeSpan.FromSeconds(30));
        await subscription.DrainAsync();

        h.Sink.ConcurrentEntries.Should().Be(
            0, "reactive-streams §1.3: OnNext for one subscription must never be re-entered");
        h.Sink.BatchCount.Should().Be(Pushes + 1, "every push is delivered exactly once, none coalesced away");
    }

    [Fact]
    public async Task The_pump_is_not_the_pushing_threads_thread()
    {
        using var h = new Harness(Light());
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Sink.Entered = entered;
        h.Sink.Hold = hold.Task;

        h.Updates.RaiseDeviceStateChanged(StateEvent(Light()));

        var reached = await Task.WhenAny(entered.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        reached.Should().BeSameAs(
            entered.Task,
            "the delivery must happen on a BACKGROUND pump: projecting a 31-device household on the UI thread " +
            "is the ANR class, and the controls-provider process has no bound UI to protect");

        h.Sink.Hold = null;
        hold.SetResult();
        await subscription.DrainAsync();
    }

    [Fact]
    public async Task A_cancelled_subscription_receives_no_further_emission()
    {
        using var h = new Harness(Light());
        var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();
        var delivered = h.Sink.BatchCount;

        subscription.Dispose();
        subscription.IsCancelled.Should().BeTrue();

        h.Updates.RaiseDeviceStateChanged(StateEvent(Light()));
        await subscription.DrainAsync();

        h.Sink.BatchCount.Should().Be(delivered);
    }

    [Fact]
    public async Task A_live_subscription_holds_the_device_stream_until_the_last_one_goes()
    {
        using var h = new Harness(Light());
        var first = h.Subscribe(LightId.ToString());
        var second = h.Subscribe(LightId.ToString());
        await first.DrainAsync();
        await second.DrainAsync();

        h.Updates.ActiveHolds.Should().Be(1, "one hold for the feed, not one per control");

        first.Dispose();
        h.Updates.ActiveHolds.Should().Be(1);

        second.Dispose();
        h.Updates.ActiveHolds.Should().Be(0, "a leaked hold would stream every state change to a phone nobody looks at");
    }

    [Fact]
    public async Task A_resync_re_reads_the_snapshot_for_every_live_subscription()
    {
        using var h = new Harness(Light());
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();
        var reads = h.DeviceListReads;
        var batches = h.Sink.BatchCount;

        h.Updates.RaiseResynchronised();
        await subscription.DrainAsync();

        h.DeviceListReads.Should().Be(reads + 1, "frames were missed, and only a fresh read recovers them");
        h.Sink.BatchCount.Should().Be(batches + 1);
    }

    [Fact]
    public async Task A_command_re_reads_its_device_so_the_panel_shows_the_outcome_without_a_push()
    {
        var served = Light(isOn: false, capturedAtUtc: Start);
        using var h = new Harness(served);
        h.Api.DeviceHandler = (_, _) => Task.FromResult(AsDetail(served));
        h.Feed.CommandSettleWait = () => new TaskCompletionSource().Task;
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();

        served = Light(isOn: true, capturedAtUtc: Start.AddSeconds(1));
        h.Feed.RereadAfterCommand(LightId);
        await subscription.DrainAsync();

        h.Sink.LastBatch.Should().ContainSingle().Which.IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task A_command_outcome_the_device_reports_late_is_picked_up_by_the_settle_read()
    {
        var served = Light(isOn: false, capturedAtUtc: Start);
        using var h = new Harness(served);
        h.Api.DeviceHandler = (_, _) => Task.FromResult(AsDetail(served));
        var settled = new TaskCompletionSource();
        h.Feed.CommandSettleWait = () => settled.Task;
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();

        h.Feed.RereadAfterCommand(LightId);
        await subscription.DrainAsync();
        h.Sink.LastBatch.Single().IsOn.Should().BeFalse("the device has not reported the write yet");

        served = Light(isOn: true, capturedAtUtc: Start.AddSeconds(1));
        settled.SetResult();
        await h.Sink.DeliveredUntilAsync(() => h.Sink.LastBatch.Single().IsOn);

        h.Sink.LastBatch.Single().IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task A_snapshot_read_older_than_a_push_that_landed_meanwhile_keeps_the_pushed_state()
    {
        using var h = new Harness(Light(isOn: false, capturedAtUtc: Start));
        h.Feed.CommandSettleWait = () => new TaskCompletionSource().Task;
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();

        var onTheWire = new TaskCompletionSource<TypedDeviceDetailResponse>();
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.DeviceHandler = (_, _) =>
        {
            readStarted.TrySetResult();
            return onTheWire.Task;
        };
        h.Feed.RereadAfterCommand(LightId);
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        h.Updates.RaiseDeviceStateChanged(StateEvent(
            Light(), State(("light.isOn", Toggle(false))), Start.AddSeconds(5)));
        onTheWire.SetResult(AsDetail(Light(isOn: true, capturedAtUtc: Start.AddSeconds(1))));
        await subscription.DrainAsync();

        h.Feed.TryGetPublished(LightId.ToString(), out var published).Should().BeTrue();
        published!.IsOn.Should().BeFalse("the push is newer than the read that left before it");
        h.Sink.LastBatch.Single().IsOn.Should().BeFalse();
    }

    private static DateTimeOffset StoredStamp(DateTimeOffset pushed) => new(pushed.Ticks - pushed.Ticks % 10, pushed.Offset);

    [Fact]
    public async Task A_resync_applies_the_server_snapshot_whatever_stamp_the_last_push_carried()
    {
        var pushedAt = Start.AddTicks(1_234_567);
        var served = Light(isOn: false, capturedAtUtc: pushedAt);
        using var h = new Harness();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([served]);
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();
        h.Updates.RaiseDeviceStateChanged(StateEvent(Light(), State(("light.isOn", Toggle(false))), pushedAt));
        await subscription.DrainAsync();

        served = Light(isOn: false, powerIsCritical: true, capturedAtUtc: StoredStamp(pushedAt)) with { Availability = "offline" };
        h.Updates.RaiseResynchronised();
        await subscription.DrainAsync();

        h.Sink.LastBatch.Single().Status.Should().Be(SystemControlStatus.Disabled);
        (await h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn")).Should().BeTrue(
            "a resync is how missed frames come back, so the server answers for every field");
    }

    [Fact]
    public async Task Reopening_the_panel_applies_the_server_snapshot_whatever_stamp_the_last_push_carried()
    {
        var pushedAt = Start.AddTicks(1_234_567);
        var served = Light(isOn: false, capturedAtUtc: pushedAt);
        using var h = new Harness();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([served]);
        var first = h.Subscribe(LightId.ToString());
        await first.DrainAsync();
        h.Updates.RaiseDeviceStateChanged(StateEvent(Light(), State(("light.isOn", Toggle(false))), pushedAt));
        await first.DrainAsync();
        first.Dispose();
        h.Updates.ReplaceStream();

        served = Light(isOn: false, powerIsCritical: true, capturedAtUtc: StoredStamp(pushedAt)) with { Availability = "offline" };
        using var reopened = h.Subscribe(LightId.ToString());
        await reopened.DrainAsync();

        h.Sink.LastBatch.Single().Status.Should().Be(SystemControlStatus.Disabled);
        (await h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn")).Should().BeTrue();
    }

    [Fact]
    public async Task A_push_received_before_a_command_read_left_cannot_hide_it_whatever_its_stamp()
    {
        using var h = new Harness(Light(isOn: false, capturedAtUtc: Start));
        h.Feed.CommandSettleWait = () => new TaskCompletionSource().Task;
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();
        h.Updates.RaiseDeviceStateChanged(StateEvent(Light(), State(("light.isOn", Toggle(false))), Start.AddSeconds(5)));
        await subscription.DrainAsync();

        h.Api.DeviceHandler = (_, _) => Task.FromResult(
            AsDetail(Light(isOn: true, capturedAtUtc: Start.AddSeconds(1))));
        h.Feed.RereadAfterCommand(LightId);
        await subscription.DrainAsync();

        h.Sink.LastBatch.Single().IsOn.Should().BeTrue("the read left after the push was applied");
        h.Feed.TryGetPublished(LightId.ToString(), out var published).Should().BeTrue();
        published!.IsOn.Should().BeTrue();
    }

    public static TheoryData<Exception> CommandReadFailures => new()
    {
        new ApiException(502, "bad gateway"),
        new HttpRequestException("backend unreachable"),
        new InvalidOperationException("malformed body"),
    };

    [Theory]
    [MemberData(nameof(CommandReadFailures))]
    public async Task A_failed_command_re_read_keeps_the_last_frame_and_the_subscription(Exception failure)
    {
        using var h = new Harness(Light(isOn: false, capturedAtUtc: Start));
        h.Feed.CommandSettleWait = () => Task.CompletedTask;
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();
        var batches = h.Sink.BatchCount;

        h.Api.DeviceHandler = (_, _) => Task.FromException<TypedDeviceDetailResponse>(failure);
        h.Feed.RereadAfterCommand(LightId);
        await subscription.DrainAsync();

        h.Sink.BatchCount.Should().Be(batches, "the command succeeded; only the follow-up read failed");
        h.Sink.Errors.Should().BeEmpty();
        h.Updates.RaiseDeviceStateChanged(StateEvent(Light(), State(("light.isOn", Toggle(true))), Start.AddSeconds(1)));
        await subscription.DrainAsync();
        h.Sink.LastBatch.Single().IsOn.Should().BeTrue("the subscription is still live");
    }

    [Fact]
    public async Task A_criticality_re_read_that_left_before_a_push_does_not_roll_the_pushed_state_back()
    {
        using var h = new Harness(Light(isOn: false, powerIsCritical: false, capturedAtUtc: Start));
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();
        h.Clock.Advance(TimeSpan.FromMinutes(16));

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<TypedDeviceDetailResponse>();
        h.Api.DeviceHandler = (_, _) =>
        {
            started.TrySetResult();
            return release.Task;
        };
        var decision = h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        h.Updates.RaiseDeviceStateChanged(StateEvent(Light(), State(("light.isOn", Toggle(true))), Start.AddSeconds(1)));
        release.SetResult(AsDetail(Light(isOn: false, powerIsCritical: true, capturedAtUtc: Start.AddSeconds(2))));

        (await decision).Should().BeTrue("the read's descriptor is the newest the phone has");
        h.Feed.TryGetPublished(LightId.ToString(), out var published).Should().BeTrue();
        published!.IsOn.Should().BeTrue("the push landed after the read left");
    }

    [Fact]
    public async Task A_command_re_reads_its_device_once_however_many_subscriptions_are_live()
    {
        using var h = new Harness(Light(isOn: false), TwoGangOutlet());
        h.Feed.CommandSettleWait = () => new TaskCompletionSource().Task;
        using var light = h.Subscribe(LightId.ToString());
        using var outlet = h.Subscribe(GangControlId(OutletId, 1));
        await light.DrainAsync();
        await outlet.DrainAsync();
        var reads = h.DeviceReads;

        h.Feed.RereadAfterCommand(LightId);
        await light.DrainAsync();
        await outlet.DrainAsync();

        h.DeviceReads.Should().Be(reads + 1);
    }

    [Fact]
    public async Task Commands_in_quick_succession_share_one_settle_read()
    {
        using var h = new Harness(Light(isOn: false));
        var waits = new List<TaskCompletionSource>();
        h.Feed.CommandSettleWait = () =>
        {
            var wait = new TaskCompletionSource();
            waits.Add(wait);
            return wait.Task;
        };
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();
        h.Feed.RereadAfterCommand(LightId);
        h.Feed.RereadAfterCommand(LightId);
        h.Feed.RereadAfterCommand(LightId);
        await subscription.DrainAsync();
        var reads = h.DeviceReads;

        foreach (var wait in waits)
        {
            wait.SetResult();
        }

        await h.Sink.DeliveredUntilAsync(() => h.DeviceReads > reads);
        await subscription.DrainAsync();
        h.DeviceReads.Should().Be(reads + 1, "only the last command's settle read runs");
    }

    [Fact]
    public async Task A_resync_after_the_last_subscription_went_reads_nothing()
    {
        using var h = new Harness(Light());
        var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();
        subscription.Dispose();
        var reads = h.DeviceListReads;

        h.Updates.RaiseResynchronised();

        h.DeviceListReads.Should().Be(reads);
        h.Updates.ResynchronisedSubscriberCount.Should().Be(0);
    }

    [Fact]
    public async Task Disposing_the_last_subscription_releases_the_list_and_the_stream()
    {
        using var h = new Harness(Light());
        var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();

        FeedAttachments(h).Should().BeGreaterThan(0, "a guard that starts at zero proves nothing");

        subscription.Dispose();

        FeedAttachments(h).Should().Be(0);

        h.Feed.TryGetPublished(LightId.ToString(), out var before).Should().BeTrue();
        h.Updates.RaiseDeviceStateChanged(StateEvent(
            Light(),
            State(("light.isOn", Toggle(false)))));
        h.Feed.TryGetPublished(LightId.ToString(), out var after).Should().BeTrue();
        after.Should().Be(before);
    }

    [Fact]
    public async Task Opening_the_panel_over_a_current_list_makes_no_request()
    {
        using var h = new Harness(Light());
        await h.List.GetAsync();

        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();

        h.DeviceListReads.Should().Be(1);
        h.Sink.LastBatch.Single().ControlId.Should().Be(LightId.ToString());
        h.Sink.LastBatch.Single().IsOn.Should().BeTrue();
    }

    [Fact]
    public async Task An_open_panel_is_redrawn_when_another_reader_fetches_the_list()
    {
        var served = Light();
        using var h = new Harness();
        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([served]);
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();
        var batches = h.Sink.BatchCount;

        served = Light(isOn: false);
        await h.List.RefreshAsync();
        await subscription.DrainAsync();

        h.Sink.BatchCount.Should().Be(batches + 1);
        h.Sink.LastBatch.Single().IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task Two_subscriptions_share_one_request()
    {
        using var h = new Harness(Light());
        var release = new TaskCompletionSource<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        h.Api.DevicesHandler = _ =>
        {
            Interlocked.Increment(ref requests);
            return release.Task;
        };

        using var first = h.Subscribe(LightId.ToString());
        var secondSink = new RecordingControlsSink();
        using var second = h.Feed.Subscribe([LightId.ToString()], secondSink.OnNext, secondSink.OnError);
        release.SetResult([Light()]);
        await first.DrainAsync();
        await second.DrainAsync();

        requests.Should().Be(1);
        h.Sink.BatchCount.Should().Be(1);
        secondSink.BatchCount.Should().Be(1);
    }

    [Fact]
    public async Task A_resync_then_a_list_refresh_make_one_request()
    {
        using var h = new Harness(Light());
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();
        var reads = h.DeviceListReads;

        h.Updates.RaiseResynchronised();
        await h.List.GetAsync();
        await subscription.DrainAsync();

        h.DeviceListReads.Should().Be(reads + 1);
    }

    [Fact]
    public async Task Disposing_the_feed_mid_snapshot_cancels_the_load_and_the_resumed_read_re_seeds_nothing()
    {
        using var h = new Harness(Light(), TwoGangOutlet());

        var onTheWire = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledOnTheWire = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.DevicesHandler = token =>
        {
            token.Register(() => cancelledOnTheWire.TrySetResult());
            onTheWire.TrySetResult();
            return release.Task;
        };

        var ids = new[] { LightId.ToString(), GangControlId(OutletId, 1) };
        using var subscription = h.Subscribe(ids);
        await onTheWire.Task;

        h.Feed.Dispose();
        var cancelledByDispose = async () => await cancelledOnTheWire.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancelledByDispose.Should().NotThrowAsync(
            "Dispose must cancel the reads still on the wire the way PublishSignedOutAsync does; leaving them " +
            "holds a socket, the household's response buffer and this feed alive for InitialSnapshotTimeout " +
            "after the owner let go");

        release.SetResult([Light(), TwoGangOutlet()]);
        await subscription.WhenPumpIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        InFlightSnapshotLoads(h.Feed).Should().Be(0, "the resumed catalogue load ran through to its end");

        SnapshotSize(h.Feed, "published").Should().Be(
            0,
            "MayPublish must test `disposed` too: a load that SPANS a dispose satisfies the latch, the epoch and " +
            "IsAuthenticated, so without that term it refills the published snapshot of a disposed feed");
        h.List.Current.Devices.Should().BeEmpty("the read the feed abandoned must not fill the list either");

        h.Feed.TryGetPublished(LightId.ToString(), out _).Should().BeFalse(
            "TryGetPublished backs the action path — a disposed feed must not keep answering with device names, " +
            "gangs and criticality");
        h.Feed.TryGetPublished(GangControlId(OutletId, 1), out _).Should().BeFalse();
        h.Feed.TryGetPublishedRead(LightId.ToString(), out _).Should().BeFalse(
            "and neither must the read-stamp accessor IsCriticalAsync's freshness branch is observable through");

        h.Sink.Batches.Should().NotContain(
            batch => batch.Any(d => d.Title == "Hall lamp" || d.Title == "Server socket" || d.Title == "Left"),
            "a disposed feed emits nothing, so the resumed load must not deliver the household either");
    }

    [Fact]
    public async Task A_disposed_feed_stops_answering_the_action_path_from_an_already_published_snapshot()
    {
        using var h = new Harness(Light(isOn: true, powerIsCritical: true));
        await h.Feed.LoadAllAsync();

        h.Feed.TryGetPublished(LightId.ToString(), out _).Should().BeTrue(
            "a guard that starts at false proves nothing");

        h.Feed.Dispose();

        h.Feed.TryGetPublished(LightId.ToString(), out var descriptor).Should().BeFalse(
            "SystemUI can hold a stale binding to a torn-down feed; it must not be served the household");
        descriptor.Should().BeNull();
        h.Feed.TryGetPublishedRead(LightId.ToString(), out var entry).Should().BeFalse();
        entry.Should().BeNull();
    }

    [Fact]
    public async Task A_push_with_a_null_descriptor_keeps_both_the_gang_list_and_the_critical_flag()
    {
        using var h = new Harness(TwoGangOutlet(channelsAreCritical: true));
        using var subscription = h.Subscribe(GangControlId(OutletId, 1), GangControlId(OutletId, 2));
        await subscription.DrainAsync();

        h.Sink.LastBatch.Should().HaveCount(2);
        h.Sink.LastBatch.Should().NotBeEmpty().And.OnlyContain(d => d.CriticalCapabilityKeys.Count == 1 && d.AuthRequired);

        h.Updates.RaiseDeviceStateChanged(StateEvent(
            TwoGangOutlet(),
            canonicalState: State(
                ("outlet.channels[1].isOn", Toggle(false)),
                ("outlet.channels[2].isOn", Toggle(false)))));
        await subscription.DrainAsync();

        var batch = h.Sink.LastBatch;
        batch.Should().HaveCount(2, "the coalesce preserves the GANG LIST — blanking it would drop both tiles");
        batch.Select(d => d.ControlId).Should().BeEquivalentTo(
            new[] { GangControlId(OutletId, 1), GangControlId(OutletId, 2) });
        batch.Should().NotBeEmpty().And.OnlyContain(d => !d.IsOn, "the pushed canonical values still apply");
        batch.Should().NotBeEmpty().And.OnlyContain(
            d => d.CriticalCapabilityKeys.Count == 1 && d.AuthRequired,
            "the coalesce also preserves IsCritical — blanking it would disable the gate on a flagged device");
    }

    [Fact]
    public async Task A_push_for_an_unknown_device_is_ignored()
    {
        using var h = new Harness(Light());
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();
        var delivered = h.Sink.BatchCount;

        var stranger = Device(
            Guid.Parse("99999999-9999-9999-9999-999999999999"),
            "light",
            DeviceType.Light,
            [Cap("light.isOn", CapabilityKind.Toggle)],
            [("light.isOn", Toggle(true))]);
        h.Updates.RaiseDeviceStateChanged(StateEvent(stranger));
        await subscription.DrainAsync();

        h.Sink.BatchCount.Should().Be(delivered);
        h.Sink.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task TryGetPublished_returns_the_very_descriptor_the_control_was_published_from()
    {
        using var h = new Harness(Light(isOn: true));
        var catalogue = await h.Feed.LoadAllAsync();

        h.Feed.TryGetPublished(LightId.ToString(), out var published).Should().BeTrue();
        published.Should().Be(catalogue.Single());

        h.Feed.TryGetPublished("no-such-control", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Fresh_snapshot_decides_from_cache_with_no_re_read()
    {
        using var h = new Harness(Light(powerIsCritical: true));
        await h.Feed.LoadAllAsync();
        h.Clock.Advance(TimeSpan.FromMinutes(14));

        (await h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn")).Should().BeTrue();
        (await h.Feed.IsCriticalAsync(LightId.ToString(), "light.brightness")).Should().BeFalse(
            "the gate is capability-keyed: a ToggleRange carries a power AND a level capability");

        h.DeviceReads.Should().Be(0, "fresh ⇒ no network, and therefore no dialog on a quiet house");
    }

    [Fact]
    public async Task An_idle_device_reporting_nothing_for_hours_is_still_fresh_because_the_clock_is_the_READ()
    {
        using var h = new Harness(Light(powerIsCritical: true, capturedAtUtc: Start - TimeSpan.FromHours(6)));
        await h.Feed.LoadAllAsync();
        h.Clock.Advance(TimeSpan.FromMinutes(1));

        h.Feed.TryGetPublished(LightId.ToString(), out var descriptor).Should().BeTrue();
        descriptor!.CapturedAtUtc.Should().Be(
            Start - TimeSpan.FromHours(6), "the descriptor still carries CapturedAtUtc for staleness RENDERING");
        h.Feed.TryGetPublishedRead(LightId.ToString(), out var entry).Should().BeTrue();
        entry!.DescriptorReadAtUtc.Should().Be(Start, "the deadline's clock is when REEVE read the descriptor");

        (await h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn")).Should().BeTrue();

        h.DeviceReads.Should().Be(
            0,
            "keying the deadline off CapturedAtUtc would put EVERY control past it on EVERY tap — the blanket " +
            "re-read AMENDMENT C exists to prevent");
    }

    [Fact]
    public async Task Stale_snapshot_re_reads_and_the_fresh_answer_wins_over_the_cache()
    {
        using var h = new Harness(Light(powerIsCritical: false));
        await h.Feed.LoadAllAsync();

        h.NextDetail = AsDetail(Light(powerIsCritical: true));
        h.Clock.Advance(TimeSpan.FromMinutes(16));

        (await h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn")).Should().BeTrue(
            "past the deadline the decision comes from the re-read, not from the cached false");
        h.DeviceReads.Should().Be(1, "ONE device is re-read, not the household");

        (await h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn")).Should().BeTrue();
        h.DeviceReads.Should().Be(1);
    }

    [Fact]
    public async Task Stale_snapshot_whose_re_read_throws_fails_closed()
    {
        using var h = new Harness(Light(powerIsCritical: false));
        await h.Feed.LoadAllAsync();
        h.Api.DeviceHandler = (_, _) => throw new HttpRequestException("backend unreachable");
        h.Clock.Advance(TimeSpan.FromMinutes(16));

        (await h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn")).Should().BeTrue(
            "a gate that cannot establish the flag must challenge, never dispatch");
    }

    [Fact]
    public async Task Stale_snapshot_whose_re_read_hangs_fails_closed_at_the_explicit_timeout()
    {
        using var h = new Harness(TimeSpan.FromMilliseconds(120), Light(powerIsCritical: false));
        await h.Feed.LoadAllAsync();
        h.Api.DeviceHandler = (_, _) => new TaskCompletionSource<TypedDeviceDetailResponse>().Task;
        h.Clock.Advance(TimeSpan.FromMinutes(16));

        var started = DateTimeOffset.UtcNow;
        (await h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn")).Should().BeTrue();
        (DateTimeOffset.UtcNow - started).Should().BeLessThan(
            TimeSpan.FromSeconds(10), "the bound must be the feed's own short timeout, not HttpClient's 100 s");
    }

    [Fact]
    public async Task A_definition_that_makes_a_capability_critical_challenges_the_next_action()
    {
        using var h = new Harness(Light(powerIsCritical: false));
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();

        h.Redefine(Light(powerIsCritical: true));
        await subscription.DrainAsync();
        h.Updates.RaiseDeviceStateChanged(StateEvent(Light()));
        await subscription.DrainAsync();

        (await h.Feed.PerformAsync(LightId.ToString(), SystemControlActionRequest.ForBoolean(null, false)))
            .Should().Be(SystemControlResponse.ChallengeAck);
        h.DeviceReads.Should().Be(1, "the change itself was read, the action reads nothing more");
    }

    [Fact]
    public async Task A_criticality_re_read_that_left_before_a_definition_does_not_clear_the_critical_flag()
    {
        using var h = new Harness(Light(powerIsCritical: false));
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();
        h.Clock.Advance(TimeSpan.FromMinutes(16));
        var onTheWire = new TaskCompletionSource<TypedDeviceDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        h.Api.DeviceHandler = (_, _) =>
        {
            readStarted.TrySetResult();
            return Interlocked.Increment(ref reads) == 1
                ? onTheWire.Task
                : Task.FromResult(AsDetail(Light(powerIsCritical: true)));
        };

        var answer = h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn");
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        h.Redefine(Light(powerIsCritical: true));
        onTheWire.SetResult(AsDetail(Light(powerIsCritical: false)));

        (await answer).Should().BeTrue();
        (await h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn")).Should().BeTrue();
    }

    [Fact]
    public async Task A_pushed_definition_whose_IsCritical_differs_from_the_cache_wins()
    {
        using var h = new Harness(Light(powerIsCritical: false));
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();

        (await h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn")).Should().BeFalse();

        h.Redefine(Light(powerIsCritical: true));
        await subscription.DrainAsync();

        h.Sink.LastBatch[0].AuthRequired.Should().BeTrue("criticality overrides the per-type false");
        (await h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn")).Should().BeTrue(
            "the pending guard protects the key and value but NOT the predicate, and the coalesce actively pins " +
            "a stale descriptor — so a differing pushed IsCritical must win");
        h.DeviceReads.Should().Be(1, "the change was read once, and that read re-stamped the clock, so nothing is stale");
    }

    [Fact]
    public async Task An_availability_only_push_does_not_re_stamp_the_read_clock_so_the_deadline_still_bites()
    {
        using var h = new Harness(Light(powerIsCritical: false));
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();

        h.NextDetail = AsDetail(Light(powerIsCritical: true));

        h.Clock.Advance(TimeSpan.FromMinutes(14));
        h.Updates.RaiseDeviceAvailabilityChanged(
            new DeviceAvailabilityChangedEvent(LightId, "offline", h.Clock.UtcNow));
        await subscription.DrainAsync();

        h.Sink.BatchCount.Should().Be(2, "the projection still changed, so the control is still re-published");
        h.Feed.TryGetPublishedRead(LightId.ToString(), out var entry).Should().BeTrue();
        entry!.DescriptorReadAtUtc.Should().Be(
            Start,
            "an availability flap supplies ZERO criticality information, so it must not renew the freshness " +
            "stamp — a device that flaps more often than every fifteen minutes would otherwise be fresh forever");

        h.Clock.Advance(TimeSpan.FromMinutes(2));

        (await h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn")).Should().BeTrue(
            "past the deadline the bounded re-read runs and finds the flag the admin set");
        h.DeviceReads.Should().Be(
            1,
            "AMENDMENT C's re-read branch must still be reachable: a capability flagged critical while the phone " +
            "missed the push would otherwise stay lock-screen-operable, unconfirmed, indefinitely");
    }

    [Fact]
    public async Task A_state_push_updates_IsOn_but_leaves_the_read_clock_where_it_was()
    {
        using var h = new Harness(Light(isOn: true, powerIsCritical: false));
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();

        h.NextDetail = AsDetail(Light(powerIsCritical: true));
        h.Clock.Advance(TimeSpan.FromMinutes(14));

        h.Updates.RaiseDeviceStateChanged(StateEvent(
            Light(),
            State(("light.isOn", Toggle(false)), ("light.brightness", Number(40)))));
        await subscription.DrainAsync();

        h.Sink.LastBatch[0].IsOn.Should().BeFalse("the state genuinely changed and is still published");
        h.Feed.TryGetPublishedRead(LightId.ToString(), out var entry).Should().BeTrue();
        entry!.DescriptorReadAtUtc.Should().Be(
            Start,
            "a state push carries no criticality at all — re-stamping off it " +
            "would let any device that reports every thirty seconds hold the deadline open forever");

        h.Clock.Advance(TimeSpan.FromMinutes(2));

        (await h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn")).Should().BeTrue();
        h.DeviceReads.Should().Be(1, "the stale cached false must lose to a bounded re-read");
    }

    [Fact]
    public async Task Concurrent_taps_coalesce_into_exactly_one_re_read()
    {
        using var h = new Harness(Light(powerIsCritical: false));
        await h.Feed.LoadAllAsync();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<TypedDeviceDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.DeviceHandler = (_, _) =>
        {
            h.CountDeviceRead();
            entered.TrySetResult();
            return release.Task;
        };
        h.Clock.Advance(TimeSpan.FromMinutes(16));

        var first = h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn");
        await entered.Task;
        var second = h.Feed.IsCriticalAsync(LightId.ToString(), "light.isOn");

        release.SetResult(AsDetail(Light(powerIsCritical: true)));
        var answers = await Task.WhenAll(first, second);

        answers.Should().AllBeEquivalentTo(true);
        h.DeviceReads.Should().Be(
            1, "a retap while a re-read is in flight must join it, never double-dispatch on two answers");
    }

    [Fact]
    public async Task PublishSignedOutAsync_pushes_the_signed_out_placeholders_onto_a_live_subscription()
    {
        using var h = new Harness(TwoGangOutlet());
        var ids = new[] { GangControlId(OutletId, 1), GangControlId(OutletId, 2) };
        using var subscription = h.Subscribe(ids);
        await subscription.DrainAsync();

        h.Sink.LastBatch.Should().NotBeEmpty().And.OnlyContain(d => d.Title == "Server socket" || d.Title == "Left" || d.Title == "Right");

        await ((ISignedOutControlsPublisher)h.Feed).PublishSignedOutAsync();

        h.Sink.BatchCount.Should().Be(2);
        h.Sink.LastBatch.Select(d => d.ControlId).Should().BeEquivalentTo(ids);
        h.Sink.LastBatch.Should().NotBeEmpty().And.OnlyContain(d =>
            d.Title == SessionSurfaceCoordinator.SignedOutMessage &&
            d.StatusText == SessionSurfaceCoordinator.SignedOutMessage &&
            d.Status == SystemControlStatus.Disabled);
    }

    [Fact]
    public async Task PublishSignedOutAsync_clears_the_published_cache_and_is_a_no_op_with_no_live_subscription()
    {
        using var h = new Harness(Light());
        await h.Feed.LoadAllAsync();
        h.Feed.TryGetPublished(LightId.ToString(), out _).Should().BeTrue();

        await ((ISignedOutControlsPublisher)h.Feed).PublishSignedOutAsync();

        h.Feed.TryGetPublished(LightId.ToString(), out _).Should().BeFalse(
            "the previous user's device names must not survive sign-out in the accessor the action path reads");
        h.Sink.BatchCount.Should().Be(0);
        h.Sink.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sign_out_that_lands_mid_snapshot_is_not_undone_when_the_previous_users_devices_arrive()
    {
        using var h = new Harness(Light(), TwoGangOutlet());

        var onTheWire = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken fetchToken = default;
        h.Api.DevicesHandler = token =>
        {
            fetchToken = token;
            onTheWire.TrySetResult();
            return release.Task;
        };

        var ids = new[] { LightId.ToString(), GangControlId(OutletId, 1) };
        using var subscription = h.Subscribe(ids);
        await onTheWire.Task;

        h.Session.IsAuthenticated = false;
        var scrub = ((ISignedOutControlsPublisher)h.Feed).PublishSignedOutAsync();
        var cancelledByTheScrub = fetchToken.IsCancellationRequested;

        release.SetResult([Light(), TwoGangOutlet()]);
        await scrub;
        await subscription.DrainAsync();

        cancelledByTheScrub.Should().BeTrue(
            "the scrub's drain barrier is queued BEHIND this fetch, so an uncancelled read would hold surface " +
            "five — and the coordinator's chained sign-out transition — open for HttpClient's configured 130-second timeout");

        h.Sink.LastBatch.Select(d => d.ControlId).Should().BeEquivalentTo(ids);
        h.Sink.LastBatch.Should().NotBeEmpty().And.OnlyContain(d =>
            d.Title == SessionSurfaceCoordinator.SignedOutMessage &&
            d.Status == SystemControlStatus.Disabled);
        h.Sink.Batches.Should().NotContain(
            batch => batch.Any(d => d.Title == "Hall lamp" || d.Title == "Server socket" || d.Title == "Left"),
            "a load that resumes after the scrub must not deliver the previous user's named controls — not even " +
            "for the one frame before the placeholders land");

        h.Feed.TryGetPublished(LightId.ToString(), out _).Should().BeFalse(
            "TryGetPublished backs the action path, so a resumed load refilling it would leave user A's titles, " +
            "gangs and criticality readable on a phone that has already been handed over");
        h.Feed.TryGetPublished(GangControlId(OutletId, 1), out _).Should().BeFalse();
        h.Sink.Errors.Should().BeEmpty("a load the sign-out cancelled is not a permanently broken tile");
    }

    [Fact]
    public async Task After_a_mid_snapshot_sign_out_a_hub_push_for_a_cached_device_publishes_nothing()
    {
        using var h = new Harness(Light(), TwoGangOutlet());

        var onTheWire = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.DevicesHandler = _ =>
        {
            onTheWire.TrySetResult();
            return release.Task;
        };

        using var subscription = h.Subscribe(LightId.ToString());
        await onTheWire.Task;

        h.Session.IsAuthenticated = false;
        var scrub = ((ISignedOutControlsPublisher)h.Feed).PublishSignedOutAsync();
        release.SetResult([Light(), TwoGangOutlet()]);
        await scrub;
        await subscription.DrainAsync();

        var afterTheScrub = h.Sink.BatchCount;

        h.Updates.RaiseDeviceStateChanged(StateEvent(
            Light(),
            State(("light.isOn", Toggle(false)))));
        await subscription.DrainAsync();

        h.Sink.BatchCount.Should().Be(
            afterTheScrub,
            "a push arriving after sign-out must publish nothing: re-projecting it would put user A's device name " +
            "and room back on the lock screen, after the placeholders");
        h.Sink.LastBatch.Should().NotBeEmpty().And.OnlyContain(d => d.Title == SessionSurfaceCoordinator.SignedOutMessage);
        h.Feed.TryGetPublished(LightId.ToString(), out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_push_arriving_after_sign_out_but_BEFORE_the_scrub_publishes_nothing()
    {
        using var h = new Harness(Light(isOn: true, powerIsCritical: true));
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();

        var deliveredWhileSignedIn = h.Sink.BatchCount;
        h.Feed.TryGetPublishedRead(LightId.ToString(), out var before).Should().BeTrue();

        h.Session.IsAuthenticated = false;
        h.Clock.Advance(TimeSpan.FromMinutes(1));

        h.Redefine(Light(isOn: false, powerIsCritical: true));
        h.Updates.RaiseDeviceStateChanged(StateEvent(
            Light(isOn: false, powerIsCritical: true),
            State(("light.isOn", Toggle(false)), ("light.brightness", Number(40)))));
        await subscription.DrainAsync();

        h.Sink.BatchCount.Should().Be(
            deliveredWhileSignedIn,
            "a push that lands between the sign-out and the scrub must not post a real, NAMED descriptor — user " +
            "A's device and room — to the live SystemUI subscription of a phone that has been handed over");

        h.Feed.TryGetPublishedRead(LightId.ToString(), out var after).Should().BeTrue();
        after!.Descriptor.Should().Be(before!.Descriptor, "the snapshot must not be re-projected either");
        after.DescriptorReadAtUtc.Should().Be(
            before.DescriptorReadAtUtc,
            "re-stamping here would make IsCriticalAsync answer the PREVIOUS user's criticality off the " +
            "fresh-cache branch, with no re-read");

        await ((ISignedOutControlsPublisher)h.Feed).PublishSignedOutAsync();
        h.Sink.LastBatch.Should().NotBeEmpty().And.OnlyContain(d => d.Title == SessionSurfaceCoordinator.SignedOutMessage);
    }

    [Fact]
    public async Task A_state_push_does_not_mint_channel_controls_from_state_keys()
    {
        using var h = new Harness(UnlabelledSwitch(channelsAreCritical: false, 1));
        using var subscription = h.Subscribe(GangControlId(SwitchId, 1), GangControlId(SwitchId, 2));
        await subscription.DrainAsync();

        var initialBatchCount = h.Sink.BatchCount;
        h.Updates.RaiseDeviceStateChanged(StateEvent(
            UnlabelledSwitch(channelsAreCritical: false, 1, 2),
            canonicalState: State(("switch.channels[1].isOn", Toggle(true)), ("switch.channels[2].isOn", Toggle(false)))));
        await subscription.DrainAsync();

        h.Sink.BatchCount.Should().Be(initialBatchCount,
            "state keys can update declared controls but cannot create control ids without channel declarations");
        h.DeviceReads.Should().Be(0);
    }

    [Fact]
    public async Task A_projection_withdrawal_retires_the_missing_gang_and_evicts_its_action_cache()
    {
        using var h = new Harness(TwoGangOutlet());
        var withdrawn = GangControlId(OutletId, 1);
        using var subscription = h.Subscribe(withdrawn, GangControlId(OutletId, 2));
        await subscription.DrainAsync();

        var remaining = OneGangOutlet(2);
        h.Redefine(remaining);
        await subscription.DrainAsync();

        h.Sink.LastBatch.Should().ContainSingle(d =>
            d.ControlId == withdrawn && d.Status == SystemControlStatus.Disabled &&
            d.Title == SystemControlsFeed.UnavailableControlMessage &&
            d.TemplateKind == SystemControlTemplateKind.None);
        h.Feed.TryGetPublished(withdrawn, out _).Should().BeFalse();
        h.Feed.TryGetPublished(GangControlId(OutletId, 2), out _).Should().BeTrue();
    }

    [Fact]
    public async Task A_gang_kept_in_a_new_projection_remains_published_after_a_neighbour_is_withdrawn()
    {
        using var h = new Harness(TwoGangOutlet());
        var kept = GangControlId(OutletId, 2);
        using var subscription = h.Subscribe(GangControlId(OutletId, 1), kept);
        await subscription.DrainAsync();

        var remaining = OneGangOutlet(2);
        h.Redefine(remaining);
        await subscription.DrainAsync();

        h.Sink.LastBatch.Should().ContainSingle(d => d.ControlId == kept && d.TemplateKind != SystemControlTemplateKind.None);
        h.Feed.TryGetPublished(kept, out _).Should().BeTrue();
    }

    [Fact]
    public async Task A_withdrawn_gang_that_returns_is_published_live_again()
    {
        using var h = new Harness(TwoGangOutlet());
        var gang = GangControlId(OutletId, 1);
        using var subscription = h.Subscribe(gang, GangControlId(OutletId, 2));
        await subscription.DrainAsync();

        var withoutGang = OneGangOutlet(2);
        h.Redefine(withoutGang);
        await subscription.DrainAsync();

        var restored = TwoGangOutlet();
        h.Redefine(restored);
        await subscription.DrainAsync();

        h.Sink.LastBatch.Should().ContainSingle(d => d.ControlId == gang && d.TemplateKind != SystemControlTemplateKind.None);
        h.Feed.TryGetPublished(gang, out _).Should().BeTrue();
    }

    [Fact]
    public async Task A_criticality_reread_withdrawal_retires_the_tile_for_every_live_subscription()
    {
        using var h = new Harness(TwoGangOutlet(channelsAreCritical: true));
        var gang = GangControlId(OutletId, 1);
        using var first = h.Subscribe(gang);
        await first.DrainAsync();
        var secondSink = new RecordingControlsSink();
        using var second = h.Feed.Subscribe([gang], secondSink.OnNext, secondSink.OnError);
        await second.DrainAsync();
        h.Clock.Advance(TimeSpan.FromMinutes(16));
        h.NextDetail = AsDetail(OneGangOutlet(2));

        (await h.Feed.IsCriticalAsync(gang, "outlet.channels[1].isOn")).Should().BeTrue();
        h.DeviceReads.Should().Be(1);
        await first.DrainAsync();
        await second.DrainAsync();

        h.Sink.Batches.SelectMany(batch => batch).Should().Contain(d =>
            d.ControlId == gang && d.Status == SystemControlStatus.Disabled);
        secondSink.LastBatch.Should().ContainSingle(d => d.ControlId == gang && d.Status == SystemControlStatus.Disabled);
    }

    [Fact]
    public async Task A_post_command_read_withdrawal_retires_the_tile_for_every_live_subscription()
    {
        using var h = new Harness(TwoGangOutlet());
        h.Feed.CommandSettleWait = () => Task.CompletedTask;
        var gang = GangControlId(OutletId, 1);
        using var first = h.Subscribe(gang);
        await first.DrainAsync();
        var secondSink = new RecordingControlsSink();
        using var second = h.Feed.Subscribe([gang], secondSink.OnNext, secondSink.OnError);
        await second.DrainAsync();
        h.Sink.Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        secondSink.Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.DeviceHandler = (_, _) => Task.FromResult(AsDetail(OneGangOutlet(2)));

        h.Feed.RereadAfterCommand(OutletId);
        await h.Sink.Entered.Task;
        await secondSink.Entered.Task;
        await first.DrainAsync();
        await second.DrainAsync();

        h.Sink.LastBatch.Should().ContainSingle(d => d.ControlId == gang && d.Status == SystemControlStatus.Disabled);
        secondSink.LastBatch.Should().ContainSingle(d => d.ControlId == gang && d.Status == SystemControlStatus.Disabled);
    }

    [Fact]
    public async Task An_initial_emit_withdrawal_retires_the_tile_for_an_already_live_subscription()
    {
        using var h = new Harness(TwoGangOutlet());
        var gang = GangControlId(OutletId, 1);
        using var first = h.Subscribe(gang);
        await first.DrainAsync();
        var secondSink = new RecordingControlsSink();
        using var second = h.Feed.Subscribe([gang], secondSink.OnNext, secondSink.OnError);
        await second.DrainAsync();

        h.Api.DevicesHandler = _ => Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([OneGangOutlet(2)]);
        h.Updates.ReplaceStream();
        using var third = h.Subscribe(GangControlId(OutletId, 2));
        await third.DrainAsync();
        await first.DrainAsync();
        await second.DrainAsync();

        h.Sink.Batches.SelectMany(batch => batch).Should().Contain(d =>
            d.ControlId == gang && d.Status == SystemControlStatus.Disabled);
        secondSink.LastBatch.Should().ContainSingle(d => d.ControlId == gang && d.Status == SystemControlStatus.Disabled);
    }

    [Fact]
    public async Task PublishSignedOutAsync_completes_while_a_subscription_is_parked_in_the_hub_start()
    {
        using var h = new Harness(Light());
        var negotiate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Updates.StartEntered = entered;
        h.Updates.StartBlocker = negotiate.Task;

        using var subscription = h.Subscribe(LightId.ToString());
        await entered.Task;

        h.Session.IsAuthenticated = false;
        var scrub = ((ISignedOutControlsPublisher)h.Feed).PublishSignedOutAsync();

        var finished = await Task.WhenAny(scrub, Task.Delay(TimeSpan.FromSeconds(10)));
        finished.Should().BeSameAs(
            scrub,
            "surface five must not wait out a hub negotiate: the coordinator chains transitions, so a scrub held " +
            "open here also delays the NEXT sign-in's EnablePinnedAsync/ScheduleAsync");
        await scrub;

        h.Sink.LastBatch.Should().NotBeEmpty().And.OnlyContain(d => d.Title == SessionSurfaceCoordinator.SignedOutMessage);
        h.DeviceListReads.Should().Be(0, "the load gave up inside the start; it never reached the catalogue read");
        h.Sink.Errors.Should().BeEmpty("a load the sign-out cancelled is not a permanently broken tile");

        negotiate.SetResult();
    }

    [Fact]
    public async Task The_initial_snapshot_budget_bounds_the_hub_start_as_well_as_the_catalogue_read()
    {
        using var h = Harness.WithSnapshotTimeout(TimeSpan.FromMilliseconds(150), Light());
        var negotiate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Updates.StartEntered = entered;
        h.Updates.StartBlocker = negotiate.Task;

        using var subscription = h.Subscribe(LightId.ToString());
        await entered.Task;

        var drain = subscription.DrainAsync();
        var finished = await Task.WhenAny(drain, Task.Delay(TimeSpan.FromSeconds(10)));
        finished.Should().BeSameAs(
            drain,
            "the load must give up on its OWN budget: left on HttpClient's configured 130-second timeout one unreachable " +
            "backend holds this pump — and therefore any scrub queued behind it — for that long");
        await drain;

        h.DeviceListReads.Should().Be(0, "the budget expired inside the start, before the catalogue read");

        h.Sink.Errors.Should().BeEmpty("a slow backend is not a permanently broken panel entry");
        h.Sink.LastBatch.Should().NotBeEmpty().And.OnlyContain(d =>
            d.Status == SystemControlStatus.Error && d.StatusText == SystemControlsFeed.OfflineStatusMessage);
        subscription.IsCancelled.Should().BeFalse();

        negotiate.SetResult();
    }

    [Fact]
    public async Task LoadAllAsync_bounds_the_cold_process_rehydration_with_the_snapshot_budget()
    {
        using var h = Harness.WithSnapshotTimeout(TimeSpan.FromMilliseconds(150), Light());
        var probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Session.IsAuthenticated = false;
        h.Session.InitializeBlocker = ct => probe.Task.WaitAsync(ct);

        var load = h.Feed.LoadAllAsync();

        var finished = await Task.WhenAny(load, Task.Delay(TimeSpan.FromSeconds(10)));
        finished.Should().BeSameAs(
            load,
            "the rehydration must sit inside the snapshot budget, exactly as EmitInitialAsync's does: SystemUI's " +
            "own load timeout fires long before HttpClient's, so an unbounded probe shows the user an empty " +
            "picker AND keeps the app process holding the publisher work afterwards");
        var catalogue = await load;

        h.Session.InitializeCalls.Should().Be(1);
        catalogue.Should().ContainSingle().Which.ControlId.Should().Be(
            SystemControlsFeed.SignedOutControlId,
            "a lapsed budget is swallowed by EnsureSessionRehydratedAsync, so the load falls through to the signed-out " +
            "placeholder rather than throwing at the head");
        h.DeviceListReads.Should().Be(0, "the budget expired in the rehydration, before any API call");

        probe.SetResult();
    }

    [Fact]
    public async Task LoadAllAsync_bounds_the_catalogue_read_with_the_snapshot_budget()
    {
        using var h = Harness.WithSnapshotTimeout(TimeSpan.FromMilliseconds(150), Light());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new TaskCompletionSource<IReadOnlyCollection<TypedDeviceSummaryResponse>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        h.Api.DevicesHandler = ct =>
        {
            entered.TrySetResult();
            return backend.Task.WaitAsync(ct);
        };

        var load = h.Feed.LoadAllAsync();

        var finished = await Task.WhenAny(load, Task.Delay(TimeSpan.FromSeconds(10)));
        finished.Should().BeSameAs(
            load,
            "GET /api/devices runs on the same HttpClient default the rehydration does; the picker's load must " +
            "give up on its OWN budget rather than wait the backend out");

        entered.Task.IsCompleted.Should().BeTrue("the load must actually have reached the catalogue read");
        var act = () => load;
        await act.Should().ThrowAsync<OperationCanceledException>(
            "a lapsed budget on an AUTHENTICATED load is a transport failure, reported as one — the signed-out " +
            "placeholder would tell a signed-in user to sign in");

        backend.SetResult([]);
    }

    [Fact]
    public async Task A_start_that_never_connected_is_not_cached_so_the_next_subscription_retries()
    {
        using var h = new Harness(Light());
        h.Updates.ConnectsOnStart = false;

        using var first = h.Subscribe(LightId.ToString());
        await first.DrainAsync();
        h.Updates.StartCalls.Should().Be(1);

        using var second = h.Subscribe(LightId.ToString());
        await second.DrainAsync();
        h.Updates.StartCalls.Should().Be(
            2, "a completed-but-disconnected start is not a start: the client's own retry design says re-issue");

        h.Updates.ConnectsOnStart = true;
        using var third = h.Subscribe(LightId.ToString());
        await third.DrainAsync();
        h.Updates.StartCalls.Should().Be(3);
        h.Updates.IsConnected.Should().BeTrue();

        using var fourth = h.Subscribe(LightId.ToString());
        await fourth.DrainAsync();
        h.Updates.StartCalls.Should().Be(
            3, "once CONNECTED the start IS cached — a second subscription must not race a second one");
    }

    [Fact]
    public async Task A_subscription_that_survives_a_sign_out_sign_in_pair_gets_the_new_session_back()
    {
        using var h = new Harness(Light(isOn: true));
        using var subscription = h.Subscribe(LightId.ToString());
        await subscription.DrainAsync();

        h.Session.IsAuthenticated = false;
        await ((ISignedOutControlsPublisher)h.Feed).PublishSignedOutAsync();
        h.Sink.LastBatch.Should().NotBeEmpty().And.OnlyContain(d => d.Title == SessionSurfaceCoordinator.SignedOutMessage);

        h.Session.IsAuthenticated = true;
        await ((ISignedOutControlsPublisher)h.Feed).PublishSignedInAsync();
        await subscription.DrainAsync();

        h.Sink.LastBatch.Should().ContainSingle().Which.ControlId.Should().Be(LightId.ToString());
        h.Feed.TryGetPublished(LightId.ToString(), out _).Should().BeTrue(
            "the accessor the action path reads must be refilled for the NEW session");

        h.Updates.RaiseDeviceStateChanged(StateEvent(
            Light(isOn: false),
            State(("light.isOn", Toggle(false)), ("light.brightness", Number(40)))));
        await subscription.DrainAsync();

        h.Sink.LastBatch[0].IsOn.Should().BeFalse();
    }

    [Fact]
    public async Task A_load_that_lost_the_race_to_the_scrub_does_not_lift_the_sign_out_latch()
    {
        using var h = new Harness(Light());
        using var first = h.Subscribe(LightId.ToString());
        await first.DrainAsync();

        h.Session.IsAuthenticated = false;
        await ((ISignedOutControlsPublisher)h.Feed).PublishSignedOutAsync();
        SignedOutLatch(h.Feed).Should().BeTrue("the scrub sets it");

        var beforeTheScrub = true;
        h.Session.BeforeIsAuthenticatedRead = () =>
        {
            h.Session.IsAuthenticated = beforeTheScrub;
            beforeTheScrub = false;
        };

        using var racing = h.Subscribe(LightId.ToString());
        await racing.DrainAsync();
        h.Session.BeforeIsAuthenticatedRead = null;

        SignedOutLatch(h.Feed).Should().BeTrue(
            "a load that is no longer authenticated when it takes the lock must not clear the latch");
        h.Feed.TryGetPublished(LightId.ToString(), out _).Should().BeFalse();
        h.Sink.LastBatch.Should().NotBeEmpty().And.OnlyContain(d => d.Title == SessionSurfaceCoordinator.SignedOutMessage);

        await ((ISignedOutControlsPublisher)h.Feed).PublishSignedInAsync();
        SignedOutLatch(h.Feed).Should().BeTrue(
            "PublishSignedInAsync must not lift the latch for a session that is not authenticated");
    }

    [Fact]
    public async Task A_subscription_that_errored_gets_no_further_signal_from_the_push_path_or_the_session_fan_out()
    {
        using var h = new Harness(Light(isOn: true));

        using var healthy = h.Subscribe(LightId.ToString());
        await healthy.DrainAsync();

        var brokenSink = new RecordingControlsSink();
        h.Api.DevicesHandler = _ => throw new InvalidOperationException("the catalogue contract is broken");
        h.Updates.ReplaceStream();
        using var broken = h.Feed.Subscribe([LightId.ToString()], brokenSink.OnNext, brokenSink.OnError);
        await broken.DrainAsync();

        brokenSink.Errors.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>();
        brokenSink.BatchCount.Should().Be(0);
        broken.IsCancelled.Should().BeTrue(
            "onError terminates the stream and SystemUI will not cancel for us — AOSP's " +
            "StatefulControlSubscriber.cancel() early-returns once the provider has errored");

        h.Api.DevicesHandler = _ =>
            Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>([Light(isOn: false)]);
        h.Updates.RaiseDeviceStateChanged(StateEvent(
            Light(isOn: false),
            State(("light.isOn", Toggle(false)), ("light.brightness", Number(40)))));
        await healthy.DrainAsync();

        h.Sink.LastBatch[0].IsOn.Should().BeFalse(
            "one subscription's failure must not abort the whole publisher — the healthy one still updates");
        brokenSink.BatchCount.Should().Be(
            0, "an OnNext after a terminal OnError is exactly what Flow.Subscriber forbids");

        h.Session.IsAuthenticated = false;
        await ((ISignedOutControlsPublisher)h.Feed).PublishSignedOutAsync();
        h.Session.IsAuthenticated = true;
        await ((ISignedOutControlsPublisher)h.Feed).PublishSignedInAsync();
        await healthy.DrainAsync();

        brokenSink.BatchCount.Should().Be(
            0, "PublishSignedOutAsync must not post the placeholders onto a dead subscriber");
        brokenSink.Errors.Should().ContainSingle("and no second terminal signal may follow the first");
    }

    [Fact]
    public async Task When_the_only_subscription_errors_the_hub_handlers_come_off()
    {
        using var h = new Harness(Light());
        var negotiate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Updates.StartEntered = entered;
        h.Updates.StartBlocker = negotiate.Task;
        h.Api.DevicesHandler = _ => throw new InvalidOperationException("the catalogue contract is broken");

        using var subscription = h.Subscribe(LightId.ToString());
        await entered.Task;
        FeedAttachments(h).Should().BeGreaterThan(0, "a guard that starts at zero proves nothing");

        negotiate.SetResult();
        await subscription.DrainAsync();

        h.Sink.Errors.Should().ContainSingle().Which.Should().BeOfType<InvalidOperationException>();
        FeedAttachments(h).Should().Be(
            0,
            "SystemUI never cancels an errored provider, so a subscription that does not detach ITSELF leaves the " +
            "feed's handlers on the app-wide IDeviceUpdatesClient singleton — re-projecting for a panel nobody is " +
            "looking at, and pinning this feed — for the life of the process");
    }

    [Fact]
    public async Task A_drain_taken_after_the_terminal_signal_waits_for_the_teardown_to_finish()
    {
        using var h = new Harness(Light());
        var negotiate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Updates.StartEntered = entered;
        h.Updates.StartBlocker = negotiate.Task;
        h.Api.DevicesHandler = _ => throw new InvalidOperationException("the catalogue contract is broken");

        SystemControlSubscription? failed = null;
        Task? drain = null;
        bool drainWasDoneWhenHandedBack = true;
        var onErrorRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        failed = h.Feed.Subscribe(
            [LightId.ToString()],
            _ => { },
            _ =>
            {
                drain = failed!.DrainAsync();
                drainWasDoneWhenHandedBack = drain.IsCompleted;
                onErrorRan.TrySetResult();
            });

        await entered.Task;
        FeedAttachments(h).Should().BeGreaterThan(0, "a guard that starts at zero proves nothing");
        negotiate.SetResult();

        await onErrorRan.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await drain!.WaitAsync(TimeSpan.FromSeconds(5));

        drainWasDoneWhenHandedBack.Should().BeFalse(
            "the drain was taken while the subscription still held the hub handlers, so reporting it done there " +
            "is what lets a caller read the attachments before the feed has let go");
        FeedAttachments(h).Should().Be(0, "the awaited drain must mean the teardown has finished");
    }

    [Fact]
    public async Task A_barrier_queued_behind_the_failing_load_is_released_only_after_the_handlers_come_off()
    {
        using var h = new Harness(Light());
        var negotiate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Updates.StartEntered = entered;
        h.Updates.StartBlocker = negotiate.Task;
        h.Api.DevicesHandler = _ => throw new InvalidOperationException("the catalogue contract is broken");

        using var subscription = h.Subscribe(LightId.ToString());
        await entered.Task;

        var preDrain = subscription.DrainAsync();
        preDrain.IsCompleted.Should().BeFalse("the barrier sits behind a load the StartBlocker is holding");

        bool drainWasDoneWhenTheHandlersCameOff = true;
        h.Updates.HoldReleased = () =>
            drainWasDoneWhenTheHandlersCameOff = preDrain.IsCompleted;

        negotiate.SetResult();
        await preDrain.WaitAsync(TimeSpan.FromSeconds(5));

        drainWasDoneWhenTheHandlersCameOff.Should().BeFalse(
            "releasing the barrier before onDisposed lets its awaiter read the hub handlers as still attached");
        FeedAttachments(h).Should().Be(0, "the feed must have let go by the time the barrier completes");
    }

    private static bool SignedOutLatch(SystemControlsFeed feed)
    {
        var field = typeof(SystemControlsFeed).GetField("signedOut", BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull("the latch this assertion is about must be findable");
        return (bool)field!.GetValue(feed)!;
    }

    private static int SnapshotSize(SystemControlsFeed feed, string fieldName)
    {
        var field = typeof(SystemControlsFeed).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull($"the snapshot map this assertion is about ({fieldName}) must be findable");
        return ((System.Collections.ICollection)field!.GetValue(feed)!).Count;
    }

    private static int InFlightSnapshotLoads(SystemControlsFeed feed)
    {
        var field = typeof(SystemControlsFeed).GetField(
            "inFlightSnapshotLoads", BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull("the in-flight load list this count is about must be findable");
        return ((System.Collections.ICollection)field!.GetValue(feed)!).Count;
    }

    private static int FeedAttachments(Harness h)
    {
        var changed = typeof(DeviceList).GetField("Changed", BindingFlags.Instance | BindingFlags.NonPublic);
        changed.Should().NotBeNull("the event's backing field must be findable for this guard");
        return ((changed!.GetValue(h.List) as Delegate)?.GetInvocationList().Length ?? 0)
            + h.Updates.ResynchronisedSubscriberCount
            + h.Updates.ActiveHolds;
    }

    private sealed class Harness : IDisposable
    {
        private int deviceReads;
        private readonly TypedDeviceSummaryResponse[] devices;

        public Harness(params TypedDeviceSummaryResponse[] devices)
            : this(null, null, devices)
        {
        }

        public Harness(TimeSpan rereadTimeout, params TypedDeviceSummaryResponse[] devices)
            : this(rereadTimeout, null, devices)
        {
        }

        private Harness(
            TimeSpan? rereadTimeout,
            TimeSpan? snapshotTimeout,
            TypedDeviceSummaryResponse[] initial)
        {
            devices = [.. initial];
            Api.DevicesHandler = _ =>
            {
                DeviceListReads++;
                return Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices);
            };
            Api.GetHomeHandler = _ =>
            {
                HomeReads++;
                return Task.FromResult(TestData.DefaultHome with { Name = HouseName });
            };
            Api.DeviceHandler = (id, _) =>
            {
                CountDeviceRead();
                return Task.FromResult(NextDetail ?? AsDetail(devices.First(d => d.Id == id)));
            };

            List = new DeviceList(
                Api, Session, Updates, new FakeMainThreadDispatcher(), new ClockTimeProvider(Clock.Now));
            Feed = new SystemControlsFeed(
                Api,
                Session,
                Updates,
                List,
                Clock.Now,
                criticalityStalenessDeadline: TimeSpan.FromMinutes(15),
                criticalityRereadTimeout: rereadTimeout,
                initialSnapshotTimeout: snapshotTimeout);
        }

        public static Harness WithSnapshotTimeout(
            TimeSpan snapshotTimeout,
            params TypedDeviceSummaryResponse[] devices) => new(null, snapshotTimeout, devices);

        public FakeReeveApiClient Api { get; } = new();

        public FakeSessionService Session { get; } = new();

        public FakeDeviceUpdatesClient Updates { get; } = new();

        public TestClock Clock { get; } = new(Start);

        public RecordingControlsSink Sink { get; } = new();

        public SystemControlsFeed Feed { get; }

        public DeviceList List { get; }

        public TypedDeviceDetailResponse? NextDetail { get; set; }

        public int DeviceListReads { get; private set; }

        public int HomeReads { get; private set; }

        public int DeviceReads => Volatile.Read(ref deviceReads);

        public void CountDeviceRead() => Interlocked.Increment(ref deviceReads);

        public void Redefine(TypedDeviceSummaryResponse device)
        {
            var index = Array.FindIndex(devices, held => held.Id == device.Id);
            devices[index] = device;
            Updates.RaiseDeviceChanged(device.Id);
        }

        public SystemControlSubscription Subscribe(params string[] controlIds) =>
            Feed.Subscribe(controlIds, Sink.OnNext, Sink.OnError);

        public void Dispose() => Feed.Dispose();
    }
}
