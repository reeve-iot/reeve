using System.Data;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Integrations.MatterBridge.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class MatterBridgeStateLoaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 24, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Loads_the_options_the_exposed_devices_and_the_exported_scenes_from_the_snapshot()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Loads_the_options_the_exposed_devices_and_the_exported_scenes_from_the_snapshot)}-{Guid.NewGuid():N}");
        var user = Guid.NewGuid();
        db.SeedUser(user);
        db.IntegrationSettings.Add(new IntegrationSetting(
            Guid.NewGuid(), MatterBridgeWellKnownIds.SettingsKey, "config", """{"enabled":true,"instanceId":"stored"}""", Now));
        var exposed = AddDevice(db, $$"""{"isExposed":true,"{{MatterBridgeWellKnownIds.ExportedNameKey}}":"Kitchen"}""");
        AddDevice(db, """{"isExposed":false}""");
        AddDevice(db, """{"other":1}""");
        var exported = AddScene(db, user, "Evening", isEnabled: false, isExposed: true);
        AddScene(db, user, "Morning", isEnabled: true, isExposed: false);
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        var read = pass.Db;
        var rows = await MatterBridgeStateLoader.LoadAsync(read, CancellationToken.None);

        rows.Options.Should().NotBeNull();
        rows.Options!.Enabled.Should().BeTrue();
        rows.Options.InstanceId.Should().Be("stored");
        rows.Devices.Should().ContainSingle().Which.Should().Be(new MatterDeviceRow(exposed, new MatterDeviceExposure("Kitchen", null, null)));
        rows.Scenes.Should().ContainSingle().Which.Should().Be(new MatterSceneRow(exported, "Evening", false));
    }

    [Fact]
    public async Task Without_a_stored_options_row_the_options_are_absent()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Without_a_stored_options_row_the_options_are_absent)}-{Guid.NewGuid():N}");

        await using var pass = await SnapshotPass.BeginAsync(db);
        var read = pass.Db;
        var rows = await MatterBridgeStateLoader.LoadAsync(read, CancellationToken.None);

        rows.Options.Should().BeNull();
        rows.Devices.Should().BeEmpty();
        rows.Scenes.Should().BeEmpty();
    }

    [Fact]
    public async Task Does_not_see_an_exposure_committed_after_the_snapshot()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Does_not_see_an_exposure_committed_after_the_snapshot)}-{Guid.NewGuid():N}");
        var before = AddDevice(db, """{"isExposed":true}""");
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        var read = pass.Db;
        (await MatterBridgeStateLoader.LoadAsync(read, CancellationToken.None))
            .Devices.Select(row => row.LogicalDeviceId).Should().BeEquivalentTo([before]);

        AddDevice(db, """{"isExposed":true}""");
        await db.SaveChangesAsync();

        var rows = await MatterBridgeStateLoader.LoadAsync(read, CancellationToken.None);
        rows.Devices.Select(row => row.LogicalDeviceId).Should().BeEquivalentTo([before], "the pass's snapshot predates the second exposure");
    }

    [Fact]
    public async Task An_exposed_device_carries_the_name_of_its_room_and_its_own_area_labels()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"matter_rooms_{Guid.NewGuid():N}");
        var home = new Home(Guid.NewGuid(), "Home", Now);
        var kitchen = new Room(Guid.NewGuid(), home.Id, "Kitchen", 0, null, Now);
        db.Homes.Add(home);
        db.Rooms.Add(kitchen);
        var robot = AddDevice(db, """{"isExposed":true}""", kitchen.Id);
        var other = AddDevice(db, """{"isExposed":true}""");
        db.DeviceAreaLabels.Add(new DeviceAreaLabel(robot, "7", "Cooking room"));
        db.DeviceAreaLabels.Add(new DeviceAreaLabel(robot, "8", "Lounge"));
        await db.SaveChangesAsync();

        await using var pass = await SnapshotPass.BeginAsync(db);
        var state = MatterBridgeState.Build(await MatterBridgeStateLoader.LoadAsync(pass.Db, CancellationToken.None));

        state.ExposedDevices[robot].RoomName.Should().Be("Kitchen");
        state.ExposedDevices[robot].AreaLabels.Should().Equal(new Dictionary<string, string> { ["7"] = "Cooking room", ["8"] = "Lounge" });
        state.ExposedDevices[other].RoomName.Should().BeNull();
        state.ExposedDevices[other].AreaLabels.Should().BeNull();
    }

    private static Guid AddDevice(ReeveDbContext db, string metadataJson, Guid? room = null)
    {
        var plugin = Guid.NewGuid();
        db.SeedPluginInstance(plugin);
        var source = new DeviceSource(plugin, Guid.NewGuid().ToString("N"), "Light", "test", Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", room, source, Now);
        db.LogicalDevices.Add(device);
        db.DeviceCloudExposures.Add(new DeviceCloudExposure(device.Id, plugin, JsonDocument.Parse(metadataJson), Now));
        return device.Id;
    }

    private static Guid AddScene(ReeveDbContext db, Guid user, string name, bool isEnabled, bool isExposed)
    {
        var scene = new Scene(Guid.NewGuid(), name, null, null, null, isEnabled, user, Now);
        db.Scenes.Add(scene);
        db.SceneBridgeExposures.Add(new SceneBridgeExposure(scene.Id, isExposed));
        return scene.Id;
    }
}
