using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Requests;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;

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
        repeated.Devices.Single(device => device.FriendlyName == home.LightName).CanonicalState!["light.brightness"]!.Number.Should().Be(70);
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
        await ShownInAsync(home.Bridge, device, "Kitchen");

        await ChangeAsync(db => db.Entry(db.Rooms.Single(entity => entity.Id == room)).Property(entity => entity.Name).CurrentValue = "Dining room");
        await ShownInAsync(home.Bridge, device, "Dining room");
    }

    private static Task ShownInAsync(ConnectedBridge bridge, Guid device, string room) => ClusterAcceptance.Waits.UntilAsync(
        () => bridge.Snapshots.Last().Devices.Any(sent => sent.LogicalDeviceId == device.ToString() && sent.RoomName == room),
        $"the bridge shows the device in {room}");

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

        var replica = await ReplicaHost.StartServingAsync(
            factory, services => services.AddKeyedSingleton<TimeProvider>("matter-bridge-reconcile", new FakeTimeProvider(DateTimeOffset.UtcNow)));
        (await host.PutAsJsonAsync("api/integrations/matter-bridge",
            new UpdateMatterBridgeConfigRequest(true, "round", TestAuthHandler.UserId, null, null, "Round", false, null))).EnsureSuccessStatusCode();
        foreach (var device in devices)
        {
            (await host.PutAsJsonAsync($"api/integrations/matter-bridge/devices/{device}", new UpdateMatterBridgeDeviceExposureRequest(true)))
                .EnsureSuccessStatusCode();
        }

        await factory.AwaitAppliedAsync(replica.Services);
        var bridge = await ConnectedBridge.ConnectAsync(replica.Services);
        await ClusterAcceptance.Waits.UntilAsync(
            () => bridge.Snapshots.Any(snapshot => snapshot.Devices.Count == deviceCount), "the bridge holds a picture of every device");
        return new Home(replica, bridge, devices);
    }

    private sealed record Home(ReplicaHost Replica, ConnectedBridge Bridge, IReadOnlyList<Guid> Devices) : IAsyncDisposable
    {
        public string LightName => "Light 0";

        public MatterBridgeIntegrationHost.RunningLink Link => Replica.Services.GetRequiredService<MatterBridgeIntegrationHost>().LinkForTest!;

        public ValueTask DisposeAsync() => Replica.DisposeAsync();
    }
}
