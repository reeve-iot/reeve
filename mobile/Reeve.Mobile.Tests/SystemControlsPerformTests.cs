using System.Collections.Concurrent;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.Devices;
using static Reeve.Mobile.Tests.SystemControlsFeedFixtures;

namespace Reeve.Mobile.Tests;

public sealed class SystemControlsPerformTests
{
    private static readonly DateTimeOffset Start = new(2026, 7, 25, 9, 0, 0, TimeSpan.Zero);

    private static readonly string Light1 = LightId.ToString();

    private static SystemControlActionRequest Turn(bool on, string? challengeValue = null) =>
        SystemControlActionRequest.ForBoolean(SystemControlCommandFactory.ToggleTemplateId, on, challengeValue);

    [Theory]
    [InlineData(10)]
    [InlineData(200)]
    public async Task A_tap_reads_nothing_before_the_command_and_one_device_per_read_after_it(int homeSize)
    {
        using var home = new Home(homeSize);
        using var subscription = home.Subscribe(Light1);
        await subscription.DrainAsync();
        home.Requests.Clear();

        (await home.Feed.PerformAsync(Light1, Turn(false))).Should().Be(SystemControlResponse.Ok);
        home.Settled.SetResult();
        await home.Sink.DeliveredUntilAsync(() => home.Requests.Count >= 3);

        home.Requests.Should().Equal(
            new Request("command", 0),
            new Request("device", 1),
            new Request("device", 1));
        home.Sent.Should().Equal(new SentValue(LightId, DeviceCommandValue.Toggle("light.isOn", false)));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(200)]
    public async Task A_tap_before_the_panel_holds_the_device_reads_that_one_device(int homeSize)
    {
        using var home = new Home(homeSize);

        (await home.Feed.PerformAsync(Light1, Turn(false))).Should().Be(SystemControlResponse.Ok);

        home.Requests.Should().Equal(new Request("device", 1), new Request("command", 0));
    }

    [Fact]
    public async Task A_tap_on_a_critical_control_asks_first_and_the_confirmed_tap_sends()
    {
        using var home = new Home(10) { LightIsCritical = true };
        using var subscription = home.Subscribe(Light1);
        await subscription.DrainAsync();
        home.Requests.Clear();

        (await home.Feed.PerformAsync(Light1, Turn(false))).Should().Be(SystemControlResponse.ChallengeAck);
        home.Requests.Should().BeEmpty();

        (await home.Feed.PerformAsync(Light1, Turn(false, SystemControlActionRequest.ChallengeConfirmedSentinel)))
            .Should().Be(SystemControlResponse.Ok);
        home.Requests.First().Should().Be(new Request("command", 0));
        home.Sent.Should().Equal(new SentValue(LightId, DeviceCommandValue.Toggle("light.isOn", false)));
    }

    [Fact]
    public async Task A_tap_on_one_gang_commands_that_channel_of_that_device()
    {
        using var home = new Home(10);
        home.Devices[1] = TwoGangOutlet(channelsAreCritical: false);
        var gang = GangControlId(OutletId, 2);
        using var subscription = home.Subscribe(gang);
        await subscription.DrainAsync();

        (await home.Feed.PerformAsync(gang, Turn(true))).Should().Be(SystemControlResponse.Ok);

        home.Sent.Should().Equal(
            new SentValue(OutletId, DeviceCommandValue.Toggle("outlet.channels[2].isOn", true)));
    }

    [Fact]
    public async Task A_refused_command_reaches_the_caller_and_reads_nothing_afterwards()
    {
        using var home = new Home(10);
        using var subscription = home.Subscribe(Light1);
        await subscription.DrainAsync();
        home.Requests.Clear();
        home.Api.SendCanonicalCommandHandler = (_, _, _) =>
            Task.FromException<DeviceCommandResponse>(new HttpRequestException("backend unreachable"));

        var tap = () => home.Feed.PerformAsync(Light1, Turn(false));

        await tap.Should().ThrowAsync<HttpRequestException>();
        home.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_tap_in_a_cold_process_restores_the_session_and_sends()
    {
        using var home = new Home(10);
        home.Session.IsAuthenticated = false;
        home.Session.OnInitialize = () => home.Session.IsAuthenticated = true;

        (await home.Feed.PerformAsync(Light1, Turn(false))).Should().Be(SystemControlResponse.Ok);

        home.Requests.Should().Equal(new Request("device", 1), new Request("command", 0));
    }

    [Fact]
    public async Task A_tap_with_no_session_to_restore_fails_without_a_request()
    {
        using var home = new Home(10);
        home.Session.IsAuthenticated = false;

        (await home.Feed.PerformAsync(Light1, Turn(false))).Should().Be(SystemControlResponse.Fail);

        home.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_control_that_became_critical_while_the_panel_was_idle_asks_first()
    {
        using var home = new Home(10);
        using var subscription = home.Subscribe(Light1);
        await subscription.DrainAsync();
        home.Clock.Advance(SystemControlsFeed.CriticalityStalenessDeadline);
        home.LightIsCritical = true;
        home.Requests.Clear();

        (await home.Feed.PerformAsync(Light1, Turn(false))).Should().Be(SystemControlResponse.ChallengeAck);

        home.Requests.Should().Equal(new Request("device", 1));
    }

    [Fact]
    public async Task Commands_to_two_devices_in_quick_succession_each_get_their_settle_read()
    {
        using var home = new Home(10);
        var second = home.Devices[1].Id;
        using var subscription = home.Subscribe(Light1, second.ToString());
        await subscription.DrainAsync();

        await home.Feed.PerformAsync(Light1, Turn(false));
        await home.Feed.PerformAsync(second.ToString(), Turn(false));
        await subscription.DrainAsync();
        home.IsOn = false;
        home.Settled.SetResult();
        await home.Sink.DeliveredUntilAsync(() => !home.ShowsOn(Light1) && !home.ShowsOn(second.ToString()));

        home.ShowsOn(Light1).Should().BeFalse();
        home.ShowsOn(second.ToString()).Should().BeFalse();
    }

    [Fact]
    public async Task A_tap_whose_device_read_outlives_the_session_sends_nothing()
    {
        using var home = new Home(10);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<TypedDeviceDetailResponse>();
        home.Api.DeviceHandler = (_, _) =>
        {
            started.TrySetResult();
            return answer.Task;
        };

        var tap = home.Feed.PerformAsync(
            Light1, Turn(false, SystemControlActionRequest.ChallengeConfirmedSentinel));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await home.Feed.PublishSignedOutAsync();
        answer.SetResult(AsDetail(home.Devices[0]));

        (await tap).Should().Be(SystemControlResponse.Fail);
        home.Requests.Should().BeEmpty();
        home.Feed.TryGetPublished(Light1, out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_control_id_that_names_no_device_fails_without_a_request()
    {
        using var home = new Home(1);

        (await home.Feed.PerformAsync(SystemControlsFeed.SignedOutControlId, Turn(true)))
            .Should().Be(SystemControlResponse.Fail);

        home.Requests.Should().BeEmpty();
    }

    private sealed record Request(string Kind, int DevicesReturned);

    private sealed record SentValue(Guid DeviceId, DeviceCommandValue Value);

    private sealed class Home : IDisposable
    {
        public Home(int size)
        {
            Devices = Enumerable.Range(0, size)
                .Select(i => Light(capturedAtUtc: Start) with { Id = i == 0 ? LightId : Guid.NewGuid() })
                .ToArray();

            Api.DevicesHandler = _ =>
            {
                Requests.Enqueue(new Request("list", size));
                return Task.FromResult<IReadOnlyCollection<TypedDeviceSummaryResponse>>(Devices.Select(Current).ToArray());
            };
            Api.DeviceHandler = (id, _) =>
            {
                Requests.Enqueue(new Request("device", 1));
                return Task.FromResult(AsDetail(Current(Devices.Single(d => d.Id == id))));
            };
            Api.GetHomeHandler = _ => Task.FromResult(TestData.DefaultHome with { Name = HouseName });
            var accept = Api.SendCanonicalCommandHandler;
            Api.SendCanonicalCommandHandler = (id, command, token) =>
            {
                Requests.Enqueue(new Request("command", 0));
                Sent.AddRange(command.Values.Select(value => new SentValue(id, value)));
                return accept(id, command, token);
            };

            var updates = new FakeDeviceUpdatesClient();
            var list = new DeviceList(
                Api, Session, updates, new FakeMainThreadDispatcher(), new ClockTimeProvider(Clock.Now));
            Feed = new SystemControlsFeed(Api, Session, updates, list, Clock.Now)
            {
                CommandSettleWait = () => Settled.Task,
            };
        }

        public TypedDeviceSummaryResponse[] Devices { get; }

        public bool IsOn { get; set; } = true;

        public bool LightIsCritical { get; set; }

        public ConcurrentQueue<Request> Requests { get; } = [];

        public List<SentValue> Sent { get; } = [];

        public FakeSessionService Session { get; } = new();

        public FakeReeveApiClient Api { get; } = new();

        public RecordingControlsSink Sink { get; } = new();

        public TestClock Clock { get; } = new(Start);

        public TaskCompletionSource Settled { get; } = new();

        public SystemControlsFeed Feed { get; }

        public SystemControlSubscription Subscribe(params string[] controlIds) =>
            Feed.Subscribe(controlIds, Sink.OnNext, Sink.OnError);

        public bool ShowsOn(string controlId) =>
            Feed.TryGetPublished(controlId, out var published) && published.IsOn;

        public void Dispose() => Feed.Dispose();

        private TypedDeviceSummaryResponse Current(TypedDeviceSummaryResponse device) =>
            device.DeviceType == "light"
                ? Light(isOn: IsOn, powerIsCritical: LightIsCritical, capturedAtUtc: Start) with { Id = device.Id }
                : device;
    }
}
