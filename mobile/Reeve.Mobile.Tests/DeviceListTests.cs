using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class DeviceListTests
{
    private static readonly DateTimeOffset Start = new(2026, 7, 25, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid First = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Second = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");

    public enum Change
    {
        State,
        Availability,
    }

    public enum Stamp
    {
        Older,
        Equal,
        Newer,
        Missing,
    }

    public static TheoryData<Change, Stamp> EveryChange()
    {
        var data = new TheoryData<Change, Stamp>();
        foreach (var change in Enum.GetValues<Change>())
        {
            foreach (var stamp in Enum.GetValues<Stamp>())
            {
                data.Add(change, stamp);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EveryChange))]
    public async Task A_change_during_a_fetch_survives_the_answer(Change change, Stamp stamp)
    {
        var rig = new Rig();
        await rig.LoadAsync(Device(First));
        var fetch = rig.List.RefreshAsync();

        rig.Push(change, First, stamp);
        rig.Requests[1].Answer(Device(First));
        await fetch;

        Changed(rig.Summary(First), change).Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(EveryChange))]
    public async Task A_change_handled_before_the_fetch_left_loses_to_the_answer(Change change, Stamp stamp)
    {
        var rig = new Rig();
        await rig.LoadAsync(Device(First));

        rig.Push(change, First, stamp);
        Changed(rig.Summary(First), change).Should().BeTrue();
        var fetch = rig.List.RefreshAsync();
        rig.Requests[1].Answer(Device(First));
        await fetch;

        Changed(rig.Summary(First), change).Should().BeFalse();
    }

    [Fact]
    public async Task A_push_during_the_first_fetch_reaches_a_device_not_held_yet()
    {
        var rig = new Rig();
        var fetch = rig.List.GetAsync();

        rig.Push(Change.State, First, Stamp.Newer);
        rig.Requests[0].Answer(Device(First));
        await fetch;

        Changed(rig.Summary(First), Change.State).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_late_push_of_the_source_that_lost_keeps_the_values_of_the_new_one(bool duringTheRead)
    {
        var rig = new Rig();
        var (lost, took) = (Guid.NewGuid(), Guid.NewGuid());
        await rig.LoadAsync(Device(First) with { ActiveSourceId = lost, CapturedAtUtc = Start });
        var late = new DeviceStateChangedEvent(First, null, Start.AddHours(1), Start.AddHours(1), "Fresh", "Light", LightState(true))
        {
            DeviceSourceId = lost,
        };

        var read = rig.List.ReadDeviceAsync(First);
        if (duringTheRead)
        {
            rig.Updates.RaiseDeviceStateChanged(late);
        }

        rig.DeviceReads[0].SetResult(TestData.CreateDeviceDetail(First, canControl: true) with
        {
            ActiveSourceId = took,
            CapturedAtUtc = Start.AddHours(-1),
        });
        await read;
        rig.Updates.RaiseDeviceStateChanged(late);

        rig.Summary(First).ActiveSourceId.Should().Be(took);
        rig.Summary(First).CapturedAtUtc.Should().Be(Start.AddHours(-1));
    }

    private static DeviceStateChangedEvent Spoken(Guid device, Guid source) =>
        new(device, null, Start.AddHours(1), Start.AddHours(1), "Fresh", "Light", LightState(true)) { DeviceSourceId = source };

    private static TypedDeviceDetailResponse Read(Guid device, Guid? source) =>
        TestData.CreateDeviceDetail(device, canControl: true) with { ActiveSourceId = source, CapturedAtUtc = Start };

    [Fact]
    public async Task A_push_of_a_source_the_copy_does_not_know_is_not_applied_and_the_device_is_read_again()
    {
        var rig = new Rig();
        var (lost, took) = (Guid.NewGuid(), Guid.NewGuid());
        await rig.LoadAsync(Device(First) with { ActiveSourceId = lost });

        rig.Updates.RaiseDeviceStateChanged(Spoken(First, took));

        rig.Summary(First).CapturedAtUtc.Should().NotBe(Start.AddHours(1));
        rig.DeviceReads.Should().ContainSingle();
        rig.DeviceReads[0].SetResult(Read(First, took));
        await rig.ChangedTo(First, took);
    }

    [Fact]
    public async Task Pushes_during_the_read_of_the_device_make_one_more_read()
    {
        var rig = new Rig();
        var (lost, took) = (Guid.NewGuid(), Guid.NewGuid());
        await rig.LoadAsync(Device(First) with { ActiveSourceId = lost });

        rig.Updates.RaiseDeviceStateChanged(Spoken(First, took));
        rig.Updates.RaiseDeviceStateChanged(Spoken(First, took));
        rig.Updates.RaiseDeviceStateChanged(Spoken(First, took));
        rig.DeviceReads.Should().ContainSingle();
        rig.DeviceReads[0].SetResult(Read(First, lost));
        await rig.DeviceReadsAsync(2);
        rig.DeviceReads[1].SetResult(Read(First, took));

        await rig.ChangedTo(First, took);
        rig.DeviceReads.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_push_after_a_failed_read_reads_the_device_again()
    {
        var rig = new Rig();
        var (lost, took) = (Guid.NewGuid(), Guid.NewGuid());
        await rig.LoadAsync(Device(First) with { ActiveSourceId = lost });
        rig.Updates.RaiseDeviceStateChanged(Spoken(First, took));
        rig.DeviceReads[0].SetException(new HttpRequestException("down"));
        await rig.Clock.ArmedAsync(ChangedRead.RepeatAfter, 1);
        rig.Clock.Advance(ChangedRead.RepeatAfter);
        await rig.DeviceReadsAsync(2);
        rig.DeviceReads[1].SetException(new HttpRequestException("down"));

        rig.Updates.RaiseDeviceStateChanged(Spoken(First, took));
        await rig.DeviceReadsAsync(3);
        rig.DeviceReads[2].SetResult(Read(First, took));

        await rig.ChangedTo(First, took);
    }

    [Fact]
    public async Task A_device_that_comes_back_without_an_active_source_is_read_again()
    {
        var rig = new Rig();
        var only = Guid.NewGuid();
        await rig.LoadAsync(Device(First) with { ActiveSourceId = null, Availability = "Offline" });

        rig.Updates.RaiseDeviceAvailabilityChanged(new DeviceAvailabilityChangedEvent(First, "Online", Start));
        rig.Clock.Advance(DeviceList.ReturnsGatheredFor);
        await rig.DeviceReadsAsync(1);
        rig.DeviceReads[0].SetResult(Read(First, only));

        await rig.ChangedTo(First, only);
    }

    [Fact]
    public async Task Many_devices_that_come_back_at_once_make_one_list_read()
    {
        var rig = new Rig();
        var ids = Enumerable.Range(0, DeviceList.MostReadOneByOne + 3).Select(_ => Guid.NewGuid()).ToArray();
        await rig.LoadAsync([.. ids.Select(id => Device(id) with { ActiveSourceId = null, Availability = "Offline" })]);

        foreach (var id in ids)
        {
            rig.Updates.RaiseDeviceAvailabilityChanged(new DeviceAvailabilityChangedEvent(id, "Online", Start));
        }

        rig.Clock.Advance(DeviceList.ReturnsGatheredFor);
        await rig.RequestedAsync(2);

        rig.Requests.Should().HaveCount(2);
        rig.DeviceReads.Should().BeEmpty();
    }

    [Fact]
    public async Task Several_changes_during_a_fetch_are_applied_in_arrival_order()
    {
        var rig = new Rig();
        var fetch = rig.List.GetAsync();

        rig.Updates.RaiseDeviceAvailabilityChanged(new DeviceAvailabilityChangedEvent(First, "Offline", Start));
        rig.Updates.RaiseDeviceAvailabilityChanged(new DeviceAvailabilityChangedEvent(First, "Orphaned", Start.AddHours(-1)));
        rig.Requests[0].Answer(Device(First));
        await fetch;

        rig.Summary(First).Availability.Should().Be("Orphaned");
    }

    [Fact]
    public async Task The_answer_decides_names_and_membership()
    {
        var rig = new Rig();
        await rig.LoadAsync(Device(First), Device(Second));
        var fetch = rig.List.RefreshAsync();

        rig.Push(Change.State, Second, Stamp.Newer);
        rig.Requests[1].Answer(Device(First) with { FriendlyName = "Renamed" });
        await fetch;

        rig.List.Current.Summaries().Should().ContainSingle().Which.FriendlyName.Should().Be("Renamed");
    }

    [Fact]
    public async Task A_device_read_that_left_before_the_list_read_loses_to_it()
    {
        var rig = new Rig();
        await rig.LoadAsync(Device(First));
        var read = rig.List.ReadDeviceAsync(First);
        var fetch = rig.List.RefreshAsync();

        rig.Requests[1].Answer(Device(First));
        await fetch;
        rig.DeviceReads[0].SetResult(Detail(First) with { Availability = "Offline" });
        await read;

        rig.Summary(First).Availability.Should().Be("Online");
    }

    [Fact]
    public async Task A_device_read_that_left_after_the_list_read_wins_over_it()
    {
        var rig = new Rig();
        await rig.LoadAsync(Device(First));
        var fetch = rig.List.RefreshAsync();
        var read = rig.List.ReadDeviceAsync(First);

        rig.DeviceReads[0].SetResult(Detail(First) with { Availability = "Offline" });
        await read;
        rig.Requests[1].Answer(Device(First));
        await fetch;

        rig.Summary(First).Availability.Should().Be("Offline");
    }

    [Fact]
    public async Task A_device_read_keeps_what_its_answer_does_not_carry()
    {
        var rig = new Rig();
        var pressed = new DeviceLastEventResponse(Start, 1);
        var turned = new DeviceLastRotationResponse(Start, 1, 2);
        await rig.LoadAsync(Device(First) with { Silent = true, LastEvent = pressed, LastRotation = turned });
        var read = rig.List.ReadDeviceAsync(First);

        rig.DeviceReads[0].SetResult(Detail(First) with { Availability = "Offline", CapturedAtUtc = Start.AddHours(-1) });
        var entry = await read;

        entry.Summary.Availability.Should().Be("Offline", "stamps are not compared");
        entry.Summary.Silent.Should().BeFalse("the read says whether the device is silent");
        entry.Summary.LastEvent.Should().Be(pressed);
        entry.Summary.LastRotation.Should().Be(turned);
    }

    [Fact]
    public async Task A_device_the_list_does_not_hold_is_only_returned()
    {
        var rig = new Rig();
        var read = rig.List.ReadDeviceAsync(First);

        rig.DeviceReads[0].SetResult(Detail(First));

        (await read).Summary.Id.Should().Be(First);
        rig.List.Current.Devices.Should().BeEmpty();
    }

    [Fact]
    public async Task A_tap_echo_survives_a_fetch_that_left_before_it()
    {
        var rig = new Rig();
        await rig.LoadAsync(Device(First));
        var fetch = rig.List.RefreshAsync();
        var echo = LightState(true);

        rig.List.Show(First, echo);
        rig.Requests[1].Answer(Device(First));
        await fetch;

        rig.Summary(First).CanonicalState.Should().BeSameAs(echo);
    }

    [Fact]
    public async Task A_request_that_never_answers_fails_every_reader_and_the_next_one_asks_again()
    {
        var rig = new Rig();
        var one = rig.List.GetAsync();
        var other = rig.List.GetAsync();

        rig.Clock.Advance(DeviceList.FetchLimit);

        await one.Invoking(read => read).Should().ThrowAsync<TimeoutException>();
        await other.Invoking(read => read).Should().ThrowAsync<TimeoutException>();
        rig.Requests[0].Token.IsCancellationRequested.Should().BeTrue();
        var next = rig.List.GetAsync();
        rig.Requests.Should().HaveCount(2);
        rig.Requests[1].Answer(Device(First));
        (await next).Devices.Should().ContainSingle();
    }

    [Fact]
    public async Task Two_readers_share_one_request()
    {
        var rig = new Rig();
        var one = rig.List.GetAsync();
        var other = rig.List.RefreshAsync();

        rig.Requests.Should().ContainSingle();
        rig.Requests[0].Answer(Device(First));

        (await one).Should().BeSameAs(await other);
    }

    [Fact]
    public async Task One_reader_cancelling_leaves_the_other_waiting()
    {
        var rig = new Rig();
        using var leaving = new CancellationTokenSource();
        var one = rig.List.GetAsync(leaving.Token);
        var other = rig.List.GetAsync();

        await leaving.CancelAsync();

        await one.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
        rig.Requests[0].Token.IsCancellationRequested.Should().BeFalse();
        rig.Requests[0].Answer(Device(First));
        (await other).Devices.Should().ContainSingle();
    }

    [Fact]
    public async Task The_last_reader_cancelling_cancels_the_request()
    {
        var rig = new Rig();
        using var one = new CancellationTokenSource();
        using var other = new CancellationTokenSource();
        var first = rig.List.GetAsync(one.Token);
        var second = rig.List.GetAsync(other.Token);

        one.Cancel();
        other.Cancel();

        rig.Requests[0].Token.IsCancellationRequested.Should().BeTrue();
        await first.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
        await second.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Cancelling_and_signing_out_after_a_fetch_ended_leave_its_answer_alone()
    {
        var rig = new Rig();
        using var leaving = new CancellationTokenSource();
        var read = rig.List.GetAsync(leaving.Token);
        rig.Requests[0].Answer(Device(First));
        var answered = await read;

        await leaving.CancelAsync();
        await rig.Session.LogoutAsync();

        (await read).Should().BeSameAs(answered);
        rig.List.Current.Devices.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_a_stream_the_answer_serves_for_one_minute()
    {
        var rig = new Rig();
        rig.Updates.UnbrokenStream = null;
        await rig.LoadAsync(Device(First));

        rig.Clock.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1));
        await rig.List.GetAsync();
        rig.Requests.Should().ContainSingle();

        rig.Clock.Advance(TimeSpan.FromTicks(1));
        _ = rig.List.GetAsync();
        rig.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task With_an_unbroken_stream_the_answer_serves_however_old_it_is()
    {
        var rig = new Rig();
        await rig.LoadAsync(Device(First));

        rig.Clock.Advance(TimeSpan.FromHours(12));
        await rig.List.GetAsync();

        rig.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_failure_reaches_every_reader_and_the_next_one_asks_again()
    {
        var rig = new Rig();
        await rig.LoadAsync(Device(First));
        var held = rig.List.Current;
        var one = rig.List.RefreshAsync();
        var other = rig.List.RefreshAsync();
        var failure = new HttpRequestException("down");

        rig.Requests[1].Fail(failure);

        (await one.Invoking(task => task).Should().ThrowAsync<HttpRequestException>()).Which.Should().BeSameAs(failure);
        (await other.Invoking(task => task).Should().ThrowAsync<HttpRequestException>()).Which.Should().BeSameAs(failure);
        rig.List.Current.Should().BeSameAs(held);
        _ = rig.List.RefreshAsync();
        rig.Requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_gap_during_a_fetch_is_followed_by_a_second_one_never_in_parallel()
    {
        var rig = new Rig();
        var before = rig.List.GetAsync();

        rig.Updates.ReplaceStream();
        var after = rig.List.GetAsync();
        rig.Requests.Should().ContainSingle();
        rig.Requests[0].Answer(Device(First));
        await before;
        await rig.RequestedAsync(2);
        rig.Requests[1].Answer(Device(First), Device(Second));

        (await after).Devices.Should().HaveCount(2);
        rig.MostOpen.Should().Be(1);
    }

    [Fact]
    public void A_saved_copy_is_shown_but_never_current()
    {
        var rig = new Rig();

        rig.List.OfferSaved([Device(First)]);

        rig.List.Current.Should().BeOfType<DeviceListSnapshot.Saved>();
        rig.Push(Change.State, First, Stamp.Newer);
        Changed(rig.Summary(First), Change.State).Should().BeTrue();
        _ = rig.List.GetAsync();
        rig.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_saved_copy_does_not_replace_an_answer()
    {
        var rig = new Rig();
        await rig.LoadAsync(Device(First));

        rig.List.OfferSaved([Device(Second)]);

        rig.List.Current.Summaries().Should().ContainSingle().Which.Id.Should().Be(First);
    }

    [Theory]
    [InlineData("sign-out")]
    [InlineData("user")]
    [InlineData("server")]
    public async Task Sign_out_another_user_or_another_server_clears_the_list_and_drops_the_late_answer(string how)
    {
        var rig = new Rig();
        await rig.LoadAsync(Device(First));
        var fetch = rig.List.RefreshAsync();

        switch (how)
        {
            case "sign-out":
                await rig.Session.LogoutAsync();
                break;
            case "user":
                rig.Session.CurrentUser = TestData.DefaultUser with { Id = Guid.NewGuid() };
                rig.Session.RaiseSessionChanged();
                break;
            default:
                await rig.Session.SetBaseUrlAsync("https://other.example.com");
                rig.Session.RaiseSessionChanged();
                break;
        }

        rig.List.Current.Devices.Should().BeEmpty();
        rig.Requests[1].Token.IsCancellationRequested.Should().BeTrue();
        rig.Requests[1].Answer(Device(Second));
        await fetch.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
        rig.List.Current.Devices.Should().BeEmpty();
    }

    [Fact]
    public async Task A_renewed_session_keeps_the_list()
    {
        var rig = new Rig();
        await rig.LoadAsync(Device(First));

        rig.Session.RaiseSessionChanged();

        rig.List.Current.Devices.Should().ContainSingle();
    }

    [Fact]
    public async Task A_push_after_sign_out_changes_nothing()
    {
        var rig = new Rig();
        await rig.LoadAsync(Device(First));
        await rig.Session.LogoutAsync();
        var changes = new List<DeviceListChange>();
        rig.List.Changed += changes.Add;

        rig.Push(Change.State, First, Stamp.Newer);

        rig.List.Current.Devices.Should().BeEmpty();
        changes.Should().BeEmpty();
    }

    [Fact]
    public async Task The_list_never_starts_the_hub_or_holds_the_stream()
    {
        var rig = new Rig();

        await rig.LoadAsync(Device(First));

        rig.Updates.StartCalls.Should().Be(0);
        rig.Updates.HoldsTaken.Should().Be(0);
    }

    [Fact]
    public async Task A_delayed_replaced_notice_shows_the_newest_value()
    {
        var rig = new Rig();
        var seen = new List<string>();
        rig.List.Changed += change =>
        {
            if (change is DeviceListChange.Replaced)
            {
                seen.Add(rig.Summary(First).Availability);
            }
        };
        rig.Dispatcher.Defer = true;
        await rig.LoadAsync(Device(First));

        rig.Push(Change.Availability, First, Stamp.Newer);
        rig.Dispatcher.DrainPending();

        seen.Should().Equal("Offline");
    }

    private static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> LightState(bool on) =>
        new Dictionary<string, CanonicalCapabilityStateValue?> { ["light.isOn"] = new(CapabilityKind.Toggle, Toggle: on) };

    private static TypedDeviceSummaryResponse Device(Guid id) =>
        TestData.CreateTypedDeviceSummary(id, null, null, null, null) with { CapturedAtUtc = Start };

    private static TypedDeviceDetailResponse Detail(Guid id) => TestData.CreateDeviceDetail(id);

    private static bool Changed(TypedDeviceSummaryResponse device, Change change) => change switch
    {
        Change.State => device.CanonicalState is not null,
        _ => device.Availability == "Offline",
    };

    private sealed class Request(CancellationToken token)
    {
        private readonly TaskCompletionSource<IReadOnlyCollection<TypedDeviceSummaryResponse>> source =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken Token => token;

        public Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> Task => source.Task;

        public void Answer(params TypedDeviceSummaryResponse[] devices) => source.TrySetResult(devices);

        public void Fail(Exception failure) => source.TrySetException(failure);
    }

    private sealed class Rig
    {
        private readonly ActivitySignal activity = new();
        private int open;

        public Rig()
        {
            Api = new FakeReeveApiClient
            {
                DevicesHandler = async token =>
                {
                    var request = new Request(token);
                    MostOpen = Math.Max(MostOpen, Interlocked.Increment(ref open));
                    Requests.Add(request);
                    activity.Pulse();
                    try
                    {
                        return await request.Task.WaitAsync(token);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref open);
                    }
                },
                DeviceHandler = (_, token) =>
                {
                    var source = new TaskCompletionSource<TypedDeviceDetailResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                    DeviceReads.Add(source);
                    activity.Pulse();
                    return source.Task.WaitAsync(token);
                },
            };
            List = new DeviceList(Api, Session, Updates, Dispatcher, Clock);
            List.Changed += _ => activity.Pulse();
        }

        public FakeReeveApiClient Api { get; }

        public FakeSessionService Session { get; } = new();

        public FakeDeviceUpdatesClient Updates { get; } = new();

        public FakeMainThreadDispatcher Dispatcher { get; } = new();

        public TimerObservingClock Clock { get; } = new(Start);

        public DeviceList List { get; }

        public List<Request> Requests { get; } = [];

        public List<TaskCompletionSource<TypedDeviceDetailResponse>> DeviceReads { get; } = [];

        public int MostOpen { get; private set; }

        public Task RequestedAsync(int count) => activity.UntilAsync(() => Requests.Count >= count);

        public Task DeviceReadsAsync(int count) => activity.UntilAsync(() => DeviceReads.Count >= count);

        public Task ChangedTo(Guid id, Guid source) => activity.UntilAsync(() => Summary(id).ActiveSourceId == source);

        public async Task LoadAsync(params TypedDeviceSummaryResponse[] devices)
        {
            var fetch = List.RefreshAsync();
            Requests[^1].Answer(devices);
            await fetch;
        }

        public TypedDeviceSummaryResponse Summary(Guid id) => List.Current.Find(id)!.Summary;

        public void Push(Change change, Guid id, Stamp stamp)
        {
            var at = stamp switch
            {
                Stamp.Older => Start.AddHours(-1),
                Stamp.Equal => Start,
                Stamp.Newer => Start.AddHours(1),
                _ => default,
            };

            switch (change)
            {
                case Change.State:
                    Updates.RaiseDeviceStateChanged(new DeviceStateChangedEvent(id, null, at, at, "Fresh", "Light", LightState(true)));
                    break;
                default:
                    Updates.RaiseDeviceAvailabilityChanged(new DeviceAvailabilityChangedEvent(id, "Offline", at));
                    break;
            }
        }
    }
}
