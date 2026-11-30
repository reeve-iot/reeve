using System.Diagnostics.Metrics;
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
public sealed class DeviceHubFilteredDeliveryMetricsTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public DeviceHubFilteredDeliveryMetricsTests(ReeveApiFactory factory)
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

    private IDeviceRealtimeNotifier BuildRealNotifier()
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

    private static DeviceStateChangedEvent BuildEvent(Guid deviceId)
    {
        var now = DateTimeOffset.UtcNow;
        return new DeviceStateChangedEvent(
            deviceId,
            JsonDocument.Parse("{\"on\":true}").RootElement,
            now,
            now,
            "Fresh");
    }

    private static async Task WaitForAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task OnDisconnect_clears_the_user_connection_registry()
    {
        await factory.SeedHouseholdMemberAsync();

        var userRegistry = factory.Services.GetRequiredService<IUserConnectionRegistry>();
        var startUserCount = userRegistry.UserCount;

        var connection = BuildHubConnection();
        await connection.StartAsync();
        try
        {
            await connection.InvokeAsync("SetDeviceStream", true);

            userRegistry.GetConnections(TestAuthHandler.UserId).Should().Contain(connection.ConnectionId!);
        }
        finally
        {
            await connection.DisposeAsync();
        }

        await WaitForAsync(() => userRegistry.UserCount == startUserCount, TimeSpan.FromSeconds(3));

        userRegistry.UserCount.Should().Be(startUserCount, "user-connection registry cleared on disconnect");
    }

    [Fact]
    public async Task all_authorized_sends_increment_filteredFalse_and_no_filteredTrue()
    {
        await factory.SeedHouseholdMemberAsync();
        var roomId = await factory.CreateRoomAsync("Living");
        var first = await factory.CreateDeviceAsync("dev-lamp-one", "Lamp One", roomId, controllable: false);
        var second = await factory.CreateDeviceAsync("dev-lamp-two", "Lamp Two", roomId, controllable: false);
        var sentinel = await factory.CreateDeviceAsync("dev-lamp-last", "Lamp Last", roomId, controllable: false);

        var connection = BuildHubConnection();
        var received = new List<Guid>();
        var sentinelSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<DeviceStateChangedEvent>(DeviceUpdatesHub.DeviceStateChangedMethod, evt =>
        {
            if (evt.DeviceId == sentinel) { sentinelSeen.TrySetResult(); return; }
            lock (received) { received.Add(evt.DeviceId); }
        });

        var sent = new Dictionary<bool, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished += (instrument, l) =>
        {
            if (instrument.Meter.Name == DomainMetrics.MeterName &&
                instrument.Name == "reeve_signalr_messages_sent_total")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "filtered" && tag.Value is bool filtered)
                {
                    lock (sent)
                    {
                        sent.TryGetValue(filtered, out var prev);
                        sent[filtered] = prev + measurement;
                    }
                }
            }
        });
        listener.Start();

        await connection.StartAsync();
        try
        {
            await connection.InvokeAsync("SetDeviceStream", true);

            var notifier = BuildRealNotifier();

            await notifier.NotifyDeviceStateChangedAsync(BuildEvent(first));
            await notifier.NotifyDeviceStateChangedAsync(BuildEvent(second));
            await notifier.NotifyDeviceStateChangedAsync(BuildEvent(sentinel));

            await sentinelSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));

            lock (received)
            {
                received.Should().BeEquivalentTo(new[] { first, second },
                    "both authorized devices are delivered");
            }

            lock (sent)
            {
                sent.TryGetValue(false, out var deliveredCount);
                sent.TryGetValue(true, out var filteredCount);
                deliveredCount.Should().BeGreaterThanOrEqualTo(2,
                    "filtered=false increments once per authorized send (now unconditional)");
                filteredCount.Should().Be(0,
                    "the filtered=true counter is no longer emitted");
            }
        }
        finally
        {
            await connection.DisposeAsync();
        }
    }
}
