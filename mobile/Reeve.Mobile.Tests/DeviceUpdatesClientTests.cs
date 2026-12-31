using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Automations;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class DeviceUpdatesClientTests
{
    private static DeviceUpdatesClient CreateClient(
        FakeDeviceHubConnectionFactory factory, FakeMainThreadDispatcher? dispatcher = null, RecordingLogger<DeviceUpdatesClient>? logger = null,
        TimerObservingClock? clock = null, FakeNetworkAvailability? network = null, FakeSessionManager? session = null) =>
        new(session ?? new FakeSessionManager { BaseUrl = "https://home.example.com" }, new FakeCookieSessionStore(), factory,
            dispatcher ?? new FakeMainThreadDispatcher(), network ?? new FakeNetworkAvailability(), clock ?? new TimerObservingClock(),
            logger ?? new RecordingLogger<DeviceUpdatesClient>());

    private static FakeDeviceHubConnection Failing(Exception? error = null) =>
        new() { StartFault = () => error ?? new InvalidOperationException("hub down") };

    private static FakeDeviceHubConnection Refusing() =>
        Failing(new HttpRequestException("refused", null, HttpStatusCode.Unauthorized));

    private static Task WaitingForVisibleRetryAsync(TimerObservingClock clock, int tries) =>
        clock.ArmedAsync(DeviceUpdatesClient.VisibleRetryDelay, tries + 1);

    private static DeviceStateChangedEvent SampleStateEvent(Guid? deviceId = null) =>
        new(deviceId ?? Guid.NewGuid(), null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh");

    [Fact]
    public async Task StartAsync_WhenAlreadyConnected_DoesNotBuildASecondConnection()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var client = CreateClient(factory);

        await client.StartAsync();
        await client.StartAsync();

        Assert.Equal(1, factory.CreateCalls);
        Assert.Equal(HubConnectionState.Connected, factory.Created[0].State);
    }

    [Fact]
    public async Task StartAsync_TargetsTheDevicesHubUnderTheSessionBaseUrl()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var client = CreateClient(factory);

        await client.StartAsync();

        Assert.Equal(new Uri("https://home.example.com/hubs/devices"), factory.LastHubUrl);
    }

    [Fact]
    public async Task StartAsync_WhenInitialNegotiateFails_DoesNotThrowAndDropsTheDeadConnection()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var failing = factory.Enqueue(new FakeDeviceHubConnection { StartFault = () => new InvalidOperationException("hub down") });
        var client = CreateClient(factory);

        await client.StartAsync();

        Assert.Equal(1, failing.DisposeCalls);
    }

    [Fact]
    public async Task StartAsync_WhenTheNegotiateFails_ReportsTheFailureToTheAppLog()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var cause = new InvalidOperationException("hub down");
        factory.Enqueue(new FakeDeviceHubConnection { StartFault = () => cause });
        var logger = new RecordingLogger<DeviceUpdatesClient>();
        var client = CreateClient(factory, logger: logger);

        await client.StartAsync();

        logger.Entries.Should().ContainSingle(entry => entry.Exception == cause && entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task BabyMonitorMessages_ReachSubscribersOnTheHubThread_WithoutTheMainThreadDispatcher()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var conn = factory.Enqueue(new FakeDeviceHubConnection());
        var dispatcher = new FakeMainThreadDispatcher { Defer = true };
        var client = CreateClient(factory, dispatcher);
        BabyMonitorMessage? received = null;
        client.BabyMonitorMessageReceived += m => received = m;
        await client.StartAsync();
        var sent = new BabyMonitorMessage(Guid.NewGuid(), BabyMonitorMessageKinds.Alert, DateTimeOffset.UtcNow)
        {
            EpisodeId = Guid.NewGuid(), RingCount = 2,
        };

        conn.Raise(BabyMonitorMessage.HubMethod, sent);

        received.Should().Be(sent);
        dispatcher.PostCount.Should().Be(0);
    }

    [Fact]
    public async Task DeviceEvents_AreMarshalledOntoTheMainThreadBeforeReachingSubscribers()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var conn = factory.Enqueue(new FakeDeviceHubConnection());
        var dispatcher = new FakeMainThreadDispatcher { Defer = true };
        var client = CreateClient(factory, dispatcher);

        var deliveries = 0;
        client.DeviceStateChanged += _ => deliveries++;

        await client.StartAsync();
        conn.Raise("deviceStateChanged", SampleStateEvent());

        deliveries.Should().Be(0, "the handler must not run on the hub thread — it is queued for the UI thread");
        dispatcher.PostCount.Should().BeGreaterThan(0, "the event must be routed through the main-thread dispatcher");

        dispatcher.DrainPending();
        deliveries.Should().Be(1, "once the UI thread drains, the subscriber receives the event");
    }

    [Fact]
    public async Task DeviceEvents_FromTheConnection_ForwardToSubscribers()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var conn = factory.Enqueue(new FakeDeviceHubConnection());
        var client = CreateClient(factory);

        DeviceStateChangedEvent? state = null;
        DeviceAvailabilityChangedEvent? availability = null;
        DeviceCommandStatusChangedEvent? command = null;
        client.DeviceStateChanged += e => state = e;
        DeviceDefinitionChangedEvent? definition = null;
        client.DeviceDefinitionChanged += e => definition = e;
        client.DeviceAvailabilityChanged += e => availability = e;
        client.DeviceCommandStatusChanged += e => command = e;

        await client.StartAsync();
        var deviceId = Guid.NewGuid();
        conn.Raise("deviceStateChanged", SampleStateEvent(deviceId));
        conn.Raise("deviceDefinitionChanged", new DeviceDefinitionChangedEvent(deviceId, "Light", null, []));
        conn.Raise("deviceAvailabilityChanged", new DeviceAvailabilityChangedEvent(deviceId, "Online", DateTimeOffset.UtcNow));
        conn.Raise("deviceCommandStatusChanged", new DeviceCommandStatusChangedEvent(deviceId, Guid.NewGuid(), "light.isOn", "Completed", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

        Assert.Equal(deviceId, state?.DeviceId);
        Assert.Equal(deviceId, definition?.DeviceId);
        Assert.Equal("Online", availability?.Availability);
        Assert.Equal("Completed", command?.Status);
    }

    [Fact]
    public async Task An_availability_push_older_than_the_last_applied_for_that_device_is_ignored_and_other_devices_are_unaffected()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var conn = factory.Enqueue(new FakeDeviceHubConnection());
        var client = CreateClient(factory);
        var received = new List<DeviceAvailabilityChangedEvent>();
        client.DeviceAvailabilityChanged += received.Add;
        await client.StartAsync();
        var device = Guid.NewGuid();
        var other = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow;

        conn.Raise("deviceAvailabilityChanged", new DeviceAvailabilityChangedEvent(device, "Offline", at));
        conn.Raise("deviceAvailabilityChanged", new DeviceAvailabilityChangedEvent(device, "Online", at.AddSeconds(-5)));
        conn.Raise("deviceAvailabilityChanged", new DeviceAvailabilityChangedEvent(other, "Online", at.AddSeconds(-5)));

        received.Select(e => (e.DeviceId, e.Availability)).Should().Equal((device, "Offline"), (other, "Online"));
    }

    [Fact]
    public async Task An_availability_push_with_the_same_stamp_as_the_last_applied_is_applied()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var conn = factory.Enqueue(new FakeDeviceHubConnection());
        var client = CreateClient(factory);
        var received = new List<DeviceAvailabilityChangedEvent>();
        client.DeviceAvailabilityChanged += received.Add;
        await client.StartAsync();
        var device = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow;

        conn.Raise("deviceAvailabilityChanged", new DeviceAvailabilityChangedEvent(device, "Offline", at));
        conn.Raise("deviceAvailabilityChanged", new DeviceAvailabilityChangedEvent(device, "Online", at));

        received.Select(e => e.Availability).Should().Equal("Offline", "Online");
    }

    [Fact]
    public async Task TheNotificationFrame_ForwardsToSubscribers()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var conn = factory.Enqueue(new FakeDeviceHubConnection());
        var client = CreateClient(factory);

        AutomationNotificationEvent? received = null;
        client.AutomationNotificationReceived += e => received = e;

        await client.StartAsync();
        conn.Raise("notification", new AutomationNotificationEvent("Gate", "Someone is at the gate", "info", DateTimeOffset.UtcNow));

        received?.Title.Should().Be("Gate");
        received?.Level.Should().Be("info");
    }

    [Fact]
    public async Task TheNotificationFrame_IsMarshalledOntoTheMainThreadLikeTheDeviceEvents()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var conn = factory.Enqueue(new FakeDeviceHubConnection());
        var dispatcher = new FakeMainThreadDispatcher { Defer = true };
        var client = CreateClient(factory, dispatcher);

        var deliveries = 0;
        client.AutomationNotificationReceived += _ => deliveries++;

        await client.StartAsync();
        conn.Raise("notification", new AutomationNotificationEvent("Gate", "At the gate", "info", DateTimeOffset.UtcNow));

        deliveries.Should().Be(0, "the handler must not run on the hub thread");
        dispatcher.DrainPending();
        deliveries.Should().Be(1, "once the UI thread drains, the subscriber receives the frame");
    }

    [Fact]
    public async Task StopAsync_WithNoConnection_IsANoOp()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var client = CreateClient(factory);

        await client.StopAsync();

        Assert.Equal(0, factory.CreateCalls);
    }

    [Fact]
    public async Task StartAsync_ConcurrentCallers_BuildExactlyOneConnection()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var release = new TaskCompletionSource();
        factory.Enqueue(new FakeDeviceHubConnection { StartBlocker = release.Task });
        var client = CreateClient(factory);

        var first = client.StartAsync();
        var second = client.StartAsync();
        release.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(1, factory.CreateCalls);
    }

    [Fact]
    public async Task StartAsync_WithAnAlreadyCancelledToken_DoesNotThrow()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var client = CreateClient(factory);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await client.StartAsync(cts.Token);

        Assert.Equal(0, factory.CreateCalls);
    }

    [Fact]
    public async Task A_failed_first_start_is_tried_again_after_five_seconds()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        factory.Enqueue(Failing());
        var clock = new TimerObservingClock();
        var client = CreateClient(factory, clock: clock);
        await client.StartAsync();
        await WaitingForVisibleRetryAsync(clock, tries: 1);

        clock.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromMilliseconds(1));
        factory.CreateCalls.Should().Be(1);
        clock.Advance(TimeSpan.FromMilliseconds(1));

        await factory.CreatedAsync(2);
        await factory.Activity.UntilAsync(() => factory.Created[1].State == HubConnectionState.Connected);
        factory.Created[0].DisposeCalls.Should().Be(1);
    }

    [Fact]
    public async Task Every_failed_try_is_followed_by_another_however_long_the_outage_lasts()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        const int outage = 20;
        for (var i = 0; i < outage; i++)
        {
            factory.Enqueue(Failing());
        }

        var clock = new TimerObservingClock();
        var logger = new RecordingLogger<DeviceUpdatesClient>();
        var client = CreateClient(factory, logger: logger, clock: clock);
        await client.StartAsync();

        for (var tries = 1; tries <= outage; tries++)
        {
            await WaitingForVisibleRetryAsync(clock, tries);
            clock.Advance(DeviceUpdatesClient.VisibleRetryDelay);
            await factory.CreatedAsync(tries + 1);
        }

        await factory.Activity.UntilAsync(() => factory.Created[outage].State == HubConnectionState.Connected);
        logger.Entries.Count(entry => entry.Level >= LogLevel.Warning).Should().Be(1, "an outage is reported once, not every five seconds");
    }

    [Fact]
    public async Task While_the_app_is_hidden_the_next_try_waits_thirty_seconds()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        factory.Enqueue(Failing());
        var clock = new TimerObservingClock();
        var client = CreateClient(factory, clock: clock);
        await client.SetAppVisibleAsync(false);
        await client.StartAsync();
        await clock.ArmedAsync(DeviceUpdatesClient.HiddenRetryDelay, 1);

        clock.Advance(TimeSpan.FromSeconds(29));
        factory.CreateCalls.Should().Be(1);
        clock.Advance(TimeSpan.FromSeconds(1));

        await factory.CreatedAsync(2);
    }

    [Theory]
    [InlineData("network")]
    [InlineData("foreground")]
    [InlineData("start")]
    public async Task A_wake_signal_cuts_the_wait_short_and_starts_exactly_one_connection(string signal)
    {
        var factory = new FakeDeviceHubConnectionFactory();
        factory.Enqueue(Failing());
        var release = new TaskCompletionSource();
        factory.Enqueue(new FakeDeviceHubConnection { StartBlocker = release.Task });
        var clock = new TimerObservingClock();
        var network = new FakeNetworkAvailability();
        var client = CreateClient(factory, clock: clock, network: network);
        await client.SetAppVisibleAsync(false);
        await client.StartAsync();
        await clock.ArmedAsync(DeviceUpdatesClient.HiddenRetryDelay, 1);

        switch (signal)
        {
            case "network":
                network.RaiseAvailable();
                break;
            case "foreground":
                await client.SetAppVisibleAsync(true);
                break;
            default:
                await client.StartAsync();
                break;
        }

        await factory.CreatedAsync(2);
        network.RaiseAvailable();
        await client.SetAppVisibleAsync(true);
        await client.StartAsync();
        factory.CreateCalls.Should().Be(2, "signals during a try must not start a second connection beside it");

        release.SetResult();
        await factory.Activity.UntilAsync(() => factory.Created[1].State == HubConnectionState.Connected);
        factory.CreateCalls.Should().Be(2);
    }

    [Fact]
    public async Task A_wake_signal_during_a_try_that_fails_starts_the_next_try_at_once()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var release = new TaskCompletionSource();
        factory.Enqueue(new FakeDeviceHubConnection { StartBlocker = release.Task, StartFault = () => new IOException("no route") });
        var network = new FakeNetworkAvailability();
        var client = CreateClient(factory, network: network);
        var start = client.StartAsync();
        await factory.CreatedAsync(1);

        network.RaiseAvailable();
        release.SetResult();
        await start;

        await factory.CreatedAsync(2);
    }

    [Fact]
    public async Task A_try_that_never_answers_is_given_up_and_repeated()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        factory.Enqueue(new FakeDeviceHubConnection { StartBlocker = new TaskCompletionSource().Task });
        var clock = new TimerObservingClock();
        var client = CreateClient(factory, clock: clock);
        var start = client.StartAsync();
        await clock.ArmedAsync(DeviceUpdatesClient.ConnectLimit, 1);

        clock.Advance(DeviceUpdatesClient.ConnectLimit);
        await start;
        await WaitingForVisibleRetryAsync(clock, tries: 1);
        clock.Advance(DeviceUpdatesClient.VisibleRetryDelay);

        await factory.CreatedAsync(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_closed_connection_is_replaced_whether_it_broke_or_the_server_ended_it(bool broke)
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var clock = new TimerObservingClock();
        var logger = new RecordingLogger<DeviceUpdatesClient>();
        var client = CreateClient(factory, clock: clock, logger: logger);
        var received = new List<Guid>();
        client.DeviceStateChanged += e => received.Add(e.DeviceId);
        await client.StartAsync();
        var error = broke ? new IOException("connection reset") : null;

        factory.Created[0].Lose(error);
        await clock.ArmedAsync(DeviceUpdatesClient.VisibleRetryDelay, 3);
        clock.Advance(DeviceUpdatesClient.VisibleRetryDelay);
        await factory.Activity.UntilAsync(() => factory.CreateCalls == 2 && factory.Created[1].State == HubConnectionState.Connected);

        factory.Created[0].DisposeCalls.Should().Be(1);
        var pushed = SampleStateEvent();
        factory.Created[1].Raise("deviceStateChanged", pushed);
        received.Should().Equal(pushed.DeviceId);
        logger.Entries.Where(entry => entry.Level >= LogLevel.Warning).Select(entry => entry.Exception)
            .Should().Equal(broke ? [error] : []);
    }

    [Fact]
    public async Task A_replacement_applies_an_availability_push_older_than_one_the_lost_connection_applied()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var client = CreateClient(factory);
        var received = new List<DeviceAvailabilityChangedEvent>();
        client.DeviceAvailabilityChanged += received.Add;
        await client.StartAsync();
        var device = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow;

        factory.Created[0].Raise("deviceAvailabilityChanged", new DeviceAvailabilityChangedEvent(device, "Offline", at));
        factory.Created[0].Lose();
        await client.StartAsync();
        await factory.Activity.UntilAsync(() => factory.CreateCalls == 2 && factory.Created[1].State == HubConnectionState.Connected);
        factory.Created[1].Raise("deviceAvailabilityChanged", new DeviceAvailabilityChangedEvent(device, "Online", at.AddSeconds(-5)));

        received.Select(e => e.Availability).Should().Equal("Offline", "Online");
    }

    [Fact]
    public async Task A_401_ends_the_loop_and_the_session()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        factory.Enqueue(Refusing());
        var clock = new TimerObservingClock();
        var network = new FakeNetworkAvailability();
        var session = new FakeSessionManager { BaseUrl = "https://home.example.com" };
        var client = CreateClient(factory, clock: clock, network: network, session: session);

        await client.StartAsync();
        await client.StopAsync();
        network.RaiseAvailable();
        clock.Advance(TimeSpan.FromMinutes(5));

        session.UnauthorizedNotifications.Should().Be(1);
        factory.CreateCalls.Should().Be(1);
        clock.Armed(DeviceUpdatesClient.VisibleRetryDelay).Should().Be(1, "only the interruption watch was armed, never a next try");
        client.IsInterrupted.Should().BeFalse();
    }

    [Fact]
    public async Task A_401_without_a_session_ends_the_loop_and_leaves_a_sign_in_under_way_alone()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        factory.Enqueue(Refusing());
        var session = new FakeSessionManager { BaseUrl = "https://home.example.com", IsAuthenticated = false };
        var client = CreateClient(factory, session: session);

        await client.StartAsync();
        await client.StopAsync();

        session.UnauthorizedNotifications.Should().Be(0);
        factory.CreateCalls.Should().Be(1);
    }

    [Fact]
    public async Task A_401_for_the_session_before_a_sign_in_does_not_end_the_new_one()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var release = new TaskCompletionSource();
        var refusing = Refusing();
        refusing.StartBlocker = release.Task;
        factory.Enqueue(refusing);
        var session = new FakeSessionManager { BaseUrl = "https://home.example.com" };
        var client = CreateClient(factory, session: session);
        var beforeSignIn = client.StartAsync();
        await factory.CreatedAsync(1);

        session.SessionEpoch++;
        var afterSignIn = client.StartAsync();
        release.SetResult();
        await Task.WhenAll(beforeSignIn, afterSignIn);

        await factory.Activity.UntilAsync(() => factory.CreateCalls == 2 && factory.Created[1].State == HubConnectionState.Connected);
        session.UnauthorizedNotifications.Should().Be(0);
    }

    [Fact]
    public async Task A_start_after_a_401_connects_again()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        factory.Enqueue(Refusing());
        var client = CreateClient(factory);
        await client.StartAsync();

        await client.StartAsync();

        client.IsConnected.Should().BeTrue();
    }

    [Fact]
    public async Task StopAsync_closes_the_connection_and_a_later_start_opens_a_fresh_one()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var client = CreateClient(factory);

        await client.StartAsync();
        await client.StopAsync();

        factory.Created[0].DisposeCalls.Should().Be(1);
        client.IsConnected.Should().BeFalse();

        await client.StartAsync();

        factory.CreateCalls.Should().Be(2);
        client.IsConnected.Should().BeTrue();
    }

    [Fact]
    public async Task StopAsync_ends_the_loop_while_it_waits_for_the_next_try()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        factory.Enqueue(Failing());
        var clock = new TimerObservingClock();
        var network = new FakeNetworkAvailability();
        var client = CreateClient(factory, clock: clock, network: network);
        await client.StartAsync();
        await WaitingForVisibleRetryAsync(clock, tries: 1);

        await client.StopAsync();
        network.RaiseAvailable();
        await client.SetAppVisibleAsync(true);
        clock.Advance(TimeSpan.FromMinutes(5));

        factory.CreateCalls.Should().Be(1);
    }

    [Fact]
    public async Task StopAsync_ends_a_try_under_way_and_releases_the_caller_of_the_start()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        factory.Enqueue(new FakeDeviceHubConnection { StartBlocker = new TaskCompletionSource().Task });
        var client = CreateClient(factory);
        var start = client.StartAsync();
        await factory.CreatedAsync(1);

        await client.StopAsync();
        await start;

        factory.Created[0].DisposeCalls.Should().Be(1);
        factory.CreateCalls.Should().Be(1);
    }

    [Fact]
    public async Task A_start_right_after_a_stop_connects_only_once_the_old_connection_is_closed()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var client = CreateClient(factory);
        await client.StartAsync();

        var stop = client.StopAsync();
        var start = client.StartAsync();
        await Task.WhenAll(stop, start);

        client.IsConnected.Should().BeTrue();
        factory.CreateCalls.Should().Be(2);
        factory.Created[0].DisposeCalls.Should().Be(1);
        factory.OpenAtCreate.Should().Equal(0, 0);
    }

    [Fact]
    public async Task A_caller_that_gives_up_waiting_does_not_end_the_loop()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var release = new TaskCompletionSource();
        factory.Enqueue(new FakeDeviceHubConnection { StartBlocker = release.Task });
        var client = CreateClient(factory);
        using var leaving = new CancellationTokenSource();
        var start = client.StartAsync(leaving.Token);
        await factory.CreatedAsync(1);

        await leaving.CancelAsync();
        await start;
        release.SetResult();

        await factory.Activity.UntilAsync(() => factory.Created[0].State == HubConnectionState.Connected);
        factory.Created[0].DisposeCalls.Should().Be(0);
    }

    [Fact]
    public async Task An_outage_longer_than_five_seconds_is_announced_and_ends_with_the_next_connection()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var clock = new TimerObservingClock();
        var network = new FakeNetworkAvailability();
        var client = CreateClient(factory, clock: clock, network: network);
        var announced = new ActivitySignal();
        client.InterruptedChanged += announced.Pulse;
        await client.StartAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        client.IsInterrupted.Should().BeFalse("a connected phone has no outage");

        factory.Enqueue(Failing());
        factory.Created[0].Lose();
        await clock.ArmedAsync(DeviceUpdatesClient.InterruptionGrace, 3);
        clock.Advance(DeviceUpdatesClient.InterruptionGrace - TimeSpan.FromMilliseconds(1));
        client.IsInterrupted.Should().BeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        client.IsInterrupted.Should().BeTrue();

        await clock.ArmedAsync(DeviceUpdatesClient.VisibleRetryDelay, 4);
        network.RaiseAvailable();
        await announced.UntilAsync(() => !client.IsInterrupted);
        client.IsConnected.Should().BeTrue();
    }

    [Fact]
    public async Task A_stopped_client_announces_no_outage()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        factory.Enqueue(Failing());
        var clock = new TimerObservingClock();
        var client = CreateClient(factory, clock: clock);
        await client.StartAsync();
        await client.StopAsync();

        clock.Advance(TimeSpan.FromMinutes(1));

        client.IsInterrupted.Should().BeFalse();
    }
}
