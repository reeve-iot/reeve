using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Requests;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.MatterBridge.Protocol;

namespace Reeve.Api.IntegrationTests.ClusterHost.MatterBridge;

[Collection("IntegrationTests")]
public sealed class MatterBridgeRoundTests(ReeveApiFactory factory) : IDisposable
{
    private readonly HttpClient host = factory.CreateClient();
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    [Theory]
    [InlineData(3)]
    [InlineData(30)]
    public async Task A_round_that_repeats_the_picture_sends_no_statement(int deviceCount)
    {
        await using var home = await StartAsync(deviceCount);
        using var statements = new MarkedStatements();
        await home.Link.RebuildOnceAsync(CancellationToken.None);

        var sent = await statements.OfAsync(() => home.Link.RebuildOnceAsync(CancellationToken.None));

        sent.Should().BeEmpty();
        var repeated = home.Bridge.Snapshots.Last();
        repeated.Devices.Select(device => Guid.Parse(device.LogicalDeviceId)).Should().BeEquivalentTo(home.Devices);
        repeated.Devices.Should().OnlyContain(device => device.Availability == "Online");
        repeated.Devices.Single(device => device.LogicalDeviceId == home.Devices[0].ToString()).CanonicalState!["light.brightness"]!.Number.Should().Be(70);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(30)]
    public async Task A_round_after_every_held_view_was_dropped_sends_one_statement(int deviceCount)
    {
        await using var home = await StartAsync(deviceCount);
        using var statements = new MarkedStatements();
        await home.Link.RebuildOnceAsync(CancellationToken.None);
        home.Replica.Services.GetRequiredService<DeviceIngestViewCache>().InvalidateAll();

        var sent = await statements.OfAsync(() => home.Link.RebuildOnceAsync(CancellationToken.None));

        sent.Should().ContainSingle();
    }

    [Fact]
    public async Task A_room_that_is_given_or_renamed_reaches_the_bridge_without_the_periodic_send()
    {
        await using var home = await StartAsync(3);
        var device = home.Devices[0];
        var room = await factory.CreateRoomAsync("Kitchen");

        await ChangeAsync(db => db.LogicalDevices.Single(entity => entity.Id == device).AssignRoom(room, DateTimeOffset.UtcNow));
        await ShownInAsync(home, device, "Kitchen");

        await ChangeAsync(db => db.Entry(db.Rooms.Single(entity => entity.Id == room)).Property(entity => entity.Name).CurrentValue = "Dining room");
        await ShownInAsync(home, device, "Dining room");
    }

    [Fact]
    public async Task A_changed_descriptor_wakes_the_bridge_only_after_the_held_view_of_the_device_was_dropped()
    {
        await using var home = await StartAsync(3);
        var device = home.Devices[0];
        var services = home.Replica.Services;
        var held = services.GetRequiredService<DeviceIngestViewCache>();
        await home.Link.RebuildOnceAsync(CancellationToken.None);
        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Light, [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, true, "Power")]);
        var atTheWake = new TaskCompletionSource<Task<DeviceIngestView?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        services.GetRequiredService<IConfigView<MatterBridgeState>>().Changed +=
            () => atTheWake.TrySetResult(held.GetAsync(device, CancellationToken.None).AsTask());

        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var state = db.DeviceCurrentStates.Single(row => db.DeviceSources.Any(source =>
                source.Id == row.DeviceSourceId && EF.Property<Guid>(source, "LogicalDeviceId") == device));
            db.Entry(state).Property(row => row.CapabilityDescriptorJson).CurrentValue =
                JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options);
            await db.SaveChangesAsync();
        }

        var seen = await await atTheWake.Task.WaitAsync(ReplicaHost.Wait);
        seen!.ActiveDescriptor!.Capabilities.Select(capability => capability.Key).Should().Equal("light.isOn");
        await HoldsBeforeThePeriodicSendAsync(
            home, devices => devices.Single(sent => sent.LogicalDeviceId == device.ToString()).AvailabilityDescriptor.Capabilities.Count == 1,
            "the bridge holds the changed descriptor");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_device_that_stops_answering_and_returns_reaches_the_bridge_without_the_periodic_send(bool storedByTheReplicaOfTheBridge)
    {
        await using var home = await StartAsync(3);
        var writer = storedByTheReplicaOfTheBridge ? home.Replica.Services : factory.Services;

        await OutageAsync(writer, outage => outage.RecordAsync(SeedIds.SystemPluginInstanceId, CancellationToken.None));
        await EveryDeviceIsAsync(home, "Offline");

        await OutageAsync(writer, outage => outage.LiftAsync(SeedIds.SystemPluginInstanceId, CancellationToken.None));
        await EveryDeviceIsAsync(home, "Online");
    }

    private static async Task OutageAsync(IServiceProvider services, Func<IPluginInstanceOutage, Task> change)
    {
        await using var scope = services.CreateAsyncScope();
        await change(scope.ServiceProvider.GetRequiredService<IPluginInstanceOutage>());
    }

    private static Task EveryDeviceIsAsync(Home home, string availability) => HoldsBeforeThePeriodicSendAsync(
        home, devices => devices.All(sent => sent.Availability == availability), $"the bridge shows every device as {availability}");

    private static Task ShownInAsync(Home home, Guid device, string room) => HoldsBeforeThePeriodicSendAsync(
        home, devices => devices.Any(sent => sent.LogicalDeviceId == device.ToString() && sent.RoomName == room),
        $"the bridge shows the device in {room}");

    private static Task HoldsBeforeThePeriodicSendAsync(Home home, Func<IReadOnlyList<MatterBridgeExposeDevice>, bool> shown, string because)
    {
        var looks = 0;
        return ClusterAcceptance.Waits.UntilAsync(
            () =>
            {
                if (shown(home.Bridge.Snapshots.Last().Devices)) return true;
                if (looks < 100 && looks++ % 10 == 0) home.Time.Advance(home.Link.ExposureSpacing);
                return false;
            },
            because);
    }

    private async Task ChangeAsync(Action<ReeveDbContext> change)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        change(db);
        await db.SaveChangesAsync();
    }

    private async Task<Home> StartAsync(int deviceCount)
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("admin-matter", SeedIds.AdministratorRoleId, true);
        var devices = new List<Guid>();
        for (var index = 0; index < deviceCount; index++)
        {
            var id = Guid.NewGuid();
            CanonicalDevice state = index % 3 == 2
                ? new SceneControllerDevice(id, $"remote-{index}", $"Remote {index}", true, DateTimeOffset.UtcNow)
                : new LightDevice(id, $"light-{index}", $"Light {index}", true, DateTimeOffset.UtcNow, IsOn: true, Brightness: 70, ColorTemperature: 3000);
            await factory.CreateTypedDeviceAsync(id, state.Type.ToString(), "{}", "{}", canonicalDevice: state);
            await factory.SetSourceHealthAsync(id, SourceHealth.Online);
            devices.Add(id);
        }

        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var replica = await ReplicaHost.StartServingAsync(
            factory, services => services.AddKeyedSingleton<TimeProvider>("matter-bridge-reconcile", time));
        (await host.PutAsJsonAsync("api/integrations/matter-bridge",
            new UpdateMatterBridgeConfigRequest(true, "round", TestAuthHandler.UserId, null, null, "Round", false))).EnsureSuccessStatusCode();
        foreach (var device in devices)
        {
            (await host.PutAsJsonAsync($"api/integrations/matter-bridge/devices/{device}", new UpdateMatterBridgeDeviceExposureRequest(true)))
                .EnsureSuccessStatusCode();
        }

        await factory.AwaitAppliedAsync(replica.Services);
        var bridge = await ConnectedBridge.ConnectAsync(replica.Services);
        await ClusterAcceptance.Waits.UntilAsync(
            () => bridge.Snapshots.Any(snapshot => snapshot.Devices.Count == deviceCount), "the bridge holds a picture of every device");
        return new Home(replica, bridge, devices, time);
    }

    private sealed record Home(ReplicaHost Replica, ConnectedBridge Bridge, IReadOnlyList<Guid> Devices, FakeTimeProvider Time) : IAsyncDisposable
    {
        public MatterBridgeIntegrationHost.RunningLink Link => Replica.Services.GetRequiredService<MatterBridgeIntegrationHost>().LinkForTest!;

        public ValueTask DisposeAsync() => Replica.DisposeAsync();
    }
}
