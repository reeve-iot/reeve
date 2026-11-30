using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class DeviceChannelLabelPersistenceTests
{
    [Fact]
    public async Task Duplicate_device_key_index_tuple_is_rejected()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Duplicate_device_key_index_tuple_is_rejected));
        var now = new DateTimeOffset(2026, 7, 22, 12, 0, 0, TimeSpan.Zero);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            externalId: "ext-1",
            friendlyName: "Kitchen outlet",
            deviceType: "Outlet",
            roomId: null,
            availability: DeviceAvailability.Online,
            now: now);
        await dbContext.SaveChangesAsync();

        dbContext.DeviceChannelLabels.Add(
            new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 1, "By the door"));
        await dbContext.SaveChangesAsync();

        dbContext.DeviceChannelLabels.Add(
            new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 1, "Different name"));

        var act = async () => await dbContext.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task Distinct_channel_indexes_coexist()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Distinct_channel_indexes_coexist));
        var now = new DateTimeOffset(2026, 7, 22, 12, 0, 0, TimeSpan.Zero);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            dbContext,
            deviceId,
            externalId: "ext-2",
            friendlyName: "Kitchen outlet",
            deviceType: "Outlet",
            roomId: null,
            availability: DeviceAvailability.Online,
            now: now);
        await dbContext.SaveChangesAsync();

        dbContext.DeviceChannelLabels.Add(
            new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 1, "By the door"));
        dbContext.DeviceChannelLabels.Add(
            new DeviceChannelLabel(Guid.NewGuid(), deviceId, "outlet.channels", 2, "By the window"));

        await dbContext.SaveChangesAsync();

        var count = await dbContext.DeviceChannelLabels
            .CountAsync(l => l.LogicalDeviceId == deviceId);
        count.Should().Be(2);
    }
}
