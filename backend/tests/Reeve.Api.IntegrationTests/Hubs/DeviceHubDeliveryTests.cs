using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Api.Hubs;
using Reeve.Api.Realtime;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Api.IntegrationTests.Hubs;

[Collection("IntegrationTests")]
public sealed class DeviceHubDeliveryTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public DeviceHubDeliveryTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
    }

    private IDeviceRealtimeNotifier ResolveRealNotifier()
    {
        var sp = factory.Services;
        return new SignalRDeviceRealtimeNotifier(
            sp.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<DeviceUpdatesHub>>(),
            sp.GetRequiredService<IDeviceViewerSnapshotProvider>(),
            sp.GetRequiredService<DomainMetrics>());
    }

    private HubConnection BuildHubConnection()
    {
        return new HubConnectionBuilder()
            .WithUrl("http://localhost" + DeviceUpdatesHub.Route, options =>
            {
                options.UseTestServer(factory.Server);
            })
            .Build();
    }

    private static DeviceStateChangedEvent BuildStateChangedEvent(Guid deviceId)
    {
        var now = DateTimeOffset.UtcNow;
        return new DeviceStateChangedEvent(
            deviceId,
            JsonDocument.Parse("{\"on\":true}").RootElement,
            now,
            now,
            "Fresh");
    }

    private static async Task WaitForCountAsync(Func<int> getCount, int expected, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (getCount() >= expected)
            {
                return;
            }
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task A_connection_receives_every_device_its_user_may_see()
    {
        await factory.SeedHouseholdMemberAsync();
        var roomId = await factory.CreateRoomAsync("Living");
        var deviceA = await factory.CreateDeviceAsync("dev-a", "Lamp A", roomId, controllable: false);
        var deviceB = await factory.CreateDeviceAsync("dev-b", "Lamp B", roomId, controllable: false);

        var connection = BuildHubConnection();
        var received = new List<Guid>();
        connection.On<DeviceStateChangedEvent>(DeviceUpdatesHub.DeviceStateChangedMethod, evt =>
        {
            lock (received) { received.Add(evt.DeviceId); }
        });
        await connection.StartAsync();
        try
        {
            await connection.InvokeAsync("SetDeviceStream", true);
            var notifier = ResolveRealNotifier();
            await notifier.NotifyDeviceStateChangedAsync(BuildStateChangedEvent(deviceA));
            await notifier.NotifyDeviceStateChangedAsync(BuildStateChangedEvent(deviceB));

            await WaitForCountAsync(() => { lock (received) return received.Count; }, 2, TimeSpan.FromSeconds(5));
            lock (received)
            {
                received.Should().BeEquivalentTo(new[] { deviceA, deviceB });
            }
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task Two_connections_of_one_user_each_receive_every_device_the_user_may_see()
    {
        await factory.SeedHouseholdMemberAsync();
        var roomId = await factory.CreateRoomAsync("Living");
        var deviceA = await factory.CreateDeviceAsync("dev-a", "Lamp A", roomId, controllable: false);
        var deviceB = await factory.CreateDeviceAsync("dev-b", "Lamp B", roomId, controllable: false);
        var sentinel = await factory.CreateDeviceAsync("dev-sentinel", "Lamp Last", roomId, controllable: false);

        var connA = BuildHubConnection();
        var connB = BuildHubConnection();

        var receivedA = new List<Guid>();
        var receivedB = new List<Guid>();
        var sentinelA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentinelB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connA.On<DeviceStateChangedEvent>(DeviceUpdatesHub.DeviceStateChangedMethod, evt =>
        {
            if (evt.DeviceId == sentinel) { sentinelA.TrySetResult(); return; }
            lock (receivedA) { receivedA.Add(evt.DeviceId); }
        });
        connB.On<DeviceStateChangedEvent>(DeviceUpdatesHub.DeviceStateChangedMethod, evt =>
        {
            if (evt.DeviceId == sentinel) { sentinelB.TrySetResult(); return; }
            lock (receivedB) { receivedB.Add(evt.DeviceId); }
        });

        await connA.StartAsync();
        await connB.StartAsync();
        try
        {
            await connA.InvokeAsync("SetDeviceStream", true);
            await connB.InvokeAsync("SetDeviceStream", true);

            var notifier = ResolveRealNotifier();
            await notifier.NotifyDeviceStateChangedAsync(BuildStateChangedEvent(deviceA));
            await notifier.NotifyDeviceStateChangedAsync(BuildStateChangedEvent(deviceB));
            await notifier.NotifyDeviceStateChangedAsync(BuildStateChangedEvent(sentinel));

            await sentinelA.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await sentinelB.Task.WaitAsync(TimeSpan.FromSeconds(10));

            lock (receivedA) { receivedA.Should().BeEquivalentTo(new[] { deviceA, deviceB }); }
            lock (receivedB) { receivedB.Should().BeEquivalentTo(new[] { deviceA, deviceB }); }
        }
        finally
        {
            await connA.DisposeAsync();
            await connB.DisposeAsync();
        }
    }
}
