using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class CommandLogStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private static LogicalDevice AddDevice(ReeveDbContext db, string externalId) =>
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, Guid.NewGuid(), externalId, externalId, "Light", null, DeviceAvailability.Online, Now);

    private static DeviceCommandLog Row(LogicalDevice device, Guid? sourceId = null)
    {
        var row = new DeviceCommandLog(
            Guid.NewGuid(), device.Id, Guid.NewGuid(), "light.isOn", """[{"key":"light.isOn"}]""",
            CommandExecutionStatus.Pending, Now, sourceId);
        row.Complete(CommandExecutionStatus.Failed, Now.AddSeconds(1), "refused");
        return row;
    }

    [Fact]
    public async Task Every_field_of_a_queued_command_is_stored_and_the_same_batch_twice_stores_it_once()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var device = AddDevice(db, "lamp");
        await db.SaveChangesAsync();
        var row = Row(device, device.Sources.Single().Id);
        var writer = TestCommandLogs.For(db);

        writer.Add(row);
        await writer.FlushAsync(CancellationToken.None);
        writer.Add(row);
        await writer.FlushAsync(CancellationToken.None);

        var stored = await db.DeviceCommandLogs.AsNoTracking().SingleAsync();
        stored.Should().BeEquivalentTo(row, options => options.Excluding(log => log.LogicalDevice).Excluding(log => log.PayloadJson));
        stored.PayloadJson.Should().Contain("light.isOn");
    }

    [Fact]
    public async Task A_device_deleted_before_the_pass_drops_its_rows_and_the_others_are_stored()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var kept = AddDevice(db, "kept");
        var removed = AddDevice(db, "removed");
        await db.SaveChangesAsync();
        var writer = TestCommandLogs.For(db);
        var first = Row(kept);
        writer.Add(first);
        writer.Add(Row(removed, removed.Sources.Single().Id));
        await db.LogicalDevices.Where(device => device.Id == removed.Id).ExecuteDeleteAsync();

        await writer.FlushAsync(CancellationToken.None);

        (await db.DeviceCommandLogs.AsNoTracking().Select(log => log.Id).ToListAsync()).Should().Equal(first.Id);
    }

    [Fact]
    public async Task A_source_deleted_before_the_pass_leaves_the_row_without_a_source()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var device = AddDevice(db, "lamp");
        await db.SaveChangesAsync();
        var writer = TestCommandLogs.For(db);
        writer.Add(Row(device, Guid.NewGuid()));

        await writer.FlushAsync(CancellationToken.None);

        (await db.DeviceCommandLogs.AsNoTracking().SingleAsync()).DeviceSourceId.Should().BeNull();
    }
}
