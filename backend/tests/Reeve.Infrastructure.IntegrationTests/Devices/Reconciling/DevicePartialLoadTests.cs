using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class DevicePartialLoadTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 10, 24, 9, 0, 0, TimeSpan.Zero);

    private readonly PartedGroupRig<DeviceGroupRows> rig = new(ConfigGroup.Devices, DeviceStateLoader.Parts);
    private readonly Guid roomId = Guid.NewGuid();
    private readonly Guid pluginId = Guid.NewGuid();
    private LogicalDevice device = null!;

    public async ValueTask InitializeAsync()
    {
        var db = rig.Db;
        db.SeedHome(SeedIds.HomeId);
        db.SeedPluginInstance(pluginId);
        db.Rooms.Add(new Room(roomId, SeedIds.HomeId, "Kitchen", 0, null, Now));
        device = new LogicalDevice(
            Guid.NewGuid(), "Light", "Lamp", null, new DeviceSource(pluginId, "lamp", "Light", null, Now), Now);
        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync();
        db.Entry(device).Property(row => row.RoomId).CurrentValue = roomId;
        await db.SaveChangesAsync();
    }

    public ValueTask DisposeAsync() => rig.DisposeAsync();

    [Fact]
    public Task A_renamed_room_is_read() => rig.AssertPartialEqualsFullAsync(async () =>
    {
        var room = await rig.Db.Rooms.SingleAsync(row => row.Id == roomId);
        rig.Db.Entry(room).Property(row => row.Name).CurrentValue = "Pantry";
        await rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_deleted_room_leaves_its_devices() => rig.AssertPartialEqualsFullAsync(async () =>
    {
        rig.Db.Rooms.Remove(await rig.Db.Rooms.SingleAsync(row => row.Id == roomId));
        await rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_changed_source_is_read() => rig.AssertPartialEqualsFullAsync(async () =>
    {
        var source = await rig.Db.DeviceSources.SingleAsync(row => row.LogicalDeviceId == device.Id);
        rig.Db.Entry(source).Property(row => row.Priority).CurrentValue = 7;
        await rig.Db.SaveChangesAsync();
    });
}
