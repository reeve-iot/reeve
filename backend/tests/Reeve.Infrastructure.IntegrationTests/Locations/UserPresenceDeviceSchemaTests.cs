using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Locations;

[Collection("InfrastructureIntegration")]
public class UserPresenceDeviceSchemaTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 3, 8, 21, 54, TimeSpan.Zero);

    private readonly ReeveDbContext dbContext = TestDbContextFactory.Create(Guid.NewGuid().ToString());

    private async Task<Guid> SeedPresenceDeviceAsync(Guid userId)
    {
        var externalId = $"phone_{userId}_default";
        var source = new DeviceSource(SeedIds.SystemPluginInstanceId, externalId, "Phone", null, Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Phone", externalId, null, source, Now);
        dbContext.LogicalDevices.Add(device);
        await dbContext.SaveChangesAsync();
        dbContext.ChangeTracker.Clear();
        return device.Id;
    }

    [Fact]
    public async Task Round_trips_a_mapping_row_preserving_the_original_label_casing()
    {
        var userId = Guid.NewGuid();
        var logicalDeviceId = await SeedPresenceDeviceAsync(userId);

        dbContext.UserPresenceDevices.Add(
            new UserPresenceDevice(logicalDeviceId, userId, DeviceKind.Phone, "Pixel 8"));
        await dbContext.SaveChangesAsync();
        dbContext.ChangeTracker.Clear();

        var stored = await dbContext.UserPresenceDevices
            .SingleAsync(row => row.LogicalDeviceId == logicalDeviceId);

        stored.UserId.Should().Be(userId);
        stored.DeviceKind.Should().Be(DeviceKind.Phone);
        stored.ReporterLabel.Should().Be(
            "Pixel 8",
            "the sourceId lowercases the label, so this row is the only place the real casing survives");
    }

    [Fact]
    public async Task Stores_a_null_label_meaning_the_latest_fix_for_this_user_and_kind()
    {
        var userId = Guid.NewGuid();
        var logicalDeviceId = await SeedPresenceDeviceAsync(userId);

        dbContext.UserPresenceDevices.Add(
            new UserPresenceDevice(logicalDeviceId, userId, DeviceKind.GpsTracker, null));
        await dbContext.SaveChangesAsync();
        dbContext.ChangeTracker.Clear();

        var stored = await dbContext.UserPresenceDevices.SingleAsync();
        stored.ReporterLabel.Should().BeNull();
        stored.DeviceKind.Should().Be(DeviceKind.GpsTracker);
    }

    [Fact]
    public async Task Rejects_a_second_subject_for_the_same_logical_device()
    {
        var userId = Guid.NewGuid();
        var logicalDeviceId = await SeedPresenceDeviceAsync(userId);

        dbContext.UserPresenceDevices.Add(
            new UserPresenceDevice(logicalDeviceId, userId, DeviceKind.Phone, null));
        await dbContext.SaveChangesAsync();
        dbContext.ChangeTracker.Clear();

        dbContext.UserPresenceDevices.Add(
            new UserPresenceDevice(logicalDeviceId, Guid.NewGuid(), DeviceKind.Car, null));

        await Assert.ThrowsAsync<DbUpdateException>(() => dbContext.SaveChangesAsync());
    }

    [Fact]
    public async Task Refuses_a_subject_for_a_device_that_does_not_exist()
    {
        dbContext.UserPresenceDevices.Add(
            new UserPresenceDevice(Guid.NewGuid(), Guid.NewGuid(), DeviceKind.Phone, null));

        await Assert.ThrowsAsync<DbUpdateException>(() => dbContext.SaveChangesAsync());
    }

    [Fact]
    public async Task Deleting_the_device_takes_its_subject_row_with_it()
    {
        var userId = Guid.NewGuid();
        var logicalDeviceId = await SeedPresenceDeviceAsync(userId);
        dbContext.UserPresenceDevices.Add(
            new UserPresenceDevice(logicalDeviceId, userId, DeviceKind.Phone, "Pixel 8"));
        await dbContext.SaveChangesAsync();
        dbContext.ChangeTracker.Clear();

        var device = await dbContext.LogicalDevices.SingleAsync(d => d.Id == logicalDeviceId);
        dbContext.LogicalDevices.Remove(device);
        await dbContext.SaveChangesAsync();
        dbContext.ChangeTracker.Clear();

        (await dbContext.UserPresenceDevices.AnyAsync()).Should().BeFalse(
            "a handset deleted and re-created otherwise accumulates one orphaned subject row per lifetime");
    }

    [Fact]
    public void Rejects_an_empty_logical_device_id()
    {
        var act = () => new UserPresenceDevice(Guid.Empty, Guid.NewGuid(), DeviceKind.Phone, null);

        act.Should().Throw<ArgumentException>().WithParameterName("logicalDeviceId");
    }

    [Fact]
    public void Rejects_an_empty_user_id()
    {
        var act = () => new UserPresenceDevice(Guid.NewGuid(), Guid.Empty, DeviceKind.Phone, null);

        act.Should().Throw<ArgumentException>().WithParameterName("userId");
    }
}
