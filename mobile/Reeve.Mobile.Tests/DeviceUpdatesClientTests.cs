using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Automations;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class DeviceUpdatesClientTests
{
    private static DeviceUpdatesClient CreateClient(FakeDeviceHubConnectionFactory factory, FakeMainThreadDispatcher? dispatcher = null, RecordingLogger<DeviceUpdatesClient>? logger = null)
    {
        var session = new FakeSessionManager { BaseUrl = "https://home.example.com" };
        return new DeviceUpdatesClient(session, new FakeCookieSessionStore(), factory, dispatcher ?? new FakeMainThreadDispatcher(), logger ?? new RecordingLogger<DeviceUpdatesClient>());
    }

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
    public async Task A_dropped_connection_and_a_reconnect_that_gives_up_are_reported_to_the_app_log()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var logger = new RecordingLogger<DeviceUpdatesClient>();
        var client = CreateClient(factory, logger: logger);
        await client.StartAsync();
        var dropped = new IOException("connection reset");
        var gaveUp = new TimeoutException("reconnect gave up");

        factory.Created[0].RaiseReconnecting(dropped);
        factory.Created[0].RaiseClosed(gaveUp);
        factory.Created[0].RaiseClosed(null);

        logger.Entries.Where(entry => entry.Level >= LogLevel.Warning).Select(entry => entry.Exception)
            .Should().Equal(dropped, gaveUp);
    }

    [Fact]
    public async Task StartAsync_AfterAFailedNegotiate_RebuildsOnTheNextCall()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        factory.Enqueue(new FakeDeviceHubConnection { StartFault = () => new InvalidOperationException("hub down") });
        var healthy = factory.Enqueue(new FakeDeviceHubConnection());
        var client = CreateClient(factory);

        await client.StartAsync();
        await client.StartAsync();

        Assert.Equal(2, factory.CreateCalls);
        Assert.Same(healthy, factory.Created[1]);
        Assert.Equal(HubConnectionState.Connected, healthy.State);
    }

    [Fact]
    public async Task StartAsync_AfterConnectionPermanentlyDisconnected_RebuildsAndReSubscribes()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var first = factory.Enqueue(new FakeDeviceHubConnection());
        var second = factory.Enqueue(new FakeDeviceHubConnection());
        var client = CreateClient(factory);

        await client.StartAsync();
        first.SimulatePermanentDisconnect();

        await client.StartAsync();

        Assert.Equal(2, factory.CreateCalls);
        Assert.Equal(1, first.DisposeCalls);

        DeviceStateChangedEvent? received = null;
        client.DeviceStateChanged += e => received = e;
        var expected = SampleStateEvent();
        second.Raise("deviceStateChanged", expected);

        Assert.Equal(expected.DeviceId, received?.DeviceId);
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
        client.DeviceAvailabilityChanged += e => availability = e;
        client.DeviceCommandStatusChanged += e => command = e;

        await client.StartAsync();
        var deviceId = Guid.NewGuid();
        conn.Raise("deviceStateChanged", SampleStateEvent(deviceId));
        conn.Raise("deviceAvailabilityChanged", new DeviceAvailabilityChangedEvent(deviceId, "Online", DateTimeOffset.UtcNow));
        conn.Raise("deviceCommandStatusChanged", new DeviceCommandStatusChangedEvent(deviceId, Guid.NewGuid(), "light.isOn", "Completed", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

        Assert.Equal(deviceId, state?.DeviceId);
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
    public async Task After_a_reconnect_an_availability_push_older_than_one_applied_before_it_is_applied()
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
        conn.RaiseReconnected();
        conn.Raise("deviceAvailabilityChanged", new DeviceAvailabilityChangedEvent(device, "Online", at.AddSeconds(-5)));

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
    public async Task StopAsync_StopsAndDisposes_AndAllowsAFreshStart()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var first = factory.Enqueue(new FakeDeviceHubConnection());
        factory.Enqueue(new FakeDeviceHubConnection());
        var client = CreateClient(factory);

        await client.StartAsync();
        await client.StopAsync();

        Assert.Equal(1, first.StopCalls);
        Assert.Equal(1, first.DisposeCalls);

        await client.StartAsync();

        Assert.Equal(2, factory.CreateCalls);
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
    public async Task StartAsync_WhenReconnecting_DoesNotRebuild()
    {
        var factory = new FakeDeviceHubConnectionFactory();
        var conn = factory.Enqueue(new FakeDeviceHubConnection());
        var client = CreateClient(factory);

        await client.StartAsync();
        conn.State = HubConnectionState.Reconnecting;

        await client.StartAsync();

        Assert.Equal(1, factory.CreateCalls);
        Assert.Equal(0, conn.DisposeCalls);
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
}
