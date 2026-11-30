using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.MissingReferences;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceKeptForMetersFactsTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 18, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_device_stays_kept_while_it_exists_and_none_of_its_sources_is_heard_from()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var offline = Guid.NewGuid();
        var backOnline = Guid.NewGuid();
        var degraded = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        var oneSourceOnline = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, offline, "kept", "Kept", "EnergyMeter", null, DeviceAvailability.Offline, At);
        AddWithSecondOnlineSource(db, oneSourceOnline);
        LogicalDeviceTestBuilder.AddLogicalDevice(db, backOnline, "back", "Back", "EnergyMeter", null, DeviceAvailability.Online, At);
        LogicalDeviceTestBuilder.AddLogicalDevice(db, degraded, "degraded", "Degraded", "EnergyMeter", null, DeviceAvailability.Unknown, At);
        await db.SaveChangesAsync();

        var kept = await new EfDeviceKeptForMetersFacts(db).ReadStillKeptAsync([offline, backOnline, degraded, deleted, oneSourceOnline], CancellationToken.None);

        kept.Should().BeEquivalentTo([offline]);
    }

    private static void AddWithSecondOnlineSource(Reeve.Infrastructure.Persistence.ReeveDbContext db, Guid deviceId)
    {
        var otherInstance = Guid.NewGuid();
        db.SeedPluginInstance(otherInstance);
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, deviceId, $"merged-{deviceId:N}", "Merged", "EnergyMeter", null, DeviceAvailability.Offline, At);
        var second = new DeviceSource(otherInstance, $"second-{deviceId:N}", "EnergyMeter", null, At);
        device.AttachSource(second, At);
        db.Entry(second).State = EntityState.Added;
    }
}
