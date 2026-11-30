using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed class UtilityMeterSourceAvailabilityTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 18, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_meter_reports_its_source_device_unavailable_only_while_every_source_of_that_device_is_offline()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var otherInstance = Guid.NewGuid();
        db.SeedPluginInstance(otherInstance);
        var offlineDevice = Guid.NewGuid();
        var onlineDevice = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, offlineDevice, "kept", "Kept", "EnergyMeter", null, DeviceAvailability.Offline, At);
        LogicalDeviceTestBuilder.AddLogicalDevice(db, onlineDevice, "live", "Live", "EnergyMeter", null, DeviceAvailability.Online, At);
        var mergedDevice = Guid.NewGuid();
        var merged = LogicalDeviceTestBuilder.AddLogicalDevice(db, mergedDevice, "merged", "Merged", "EnergyMeter", null, DeviceAvailability.Offline, At);
        var second = new DeviceSource(otherInstance, "merged-second", "EnergyMeter", null, At);
        merged.AttachSource(second, At);
        db.Entry(second).State = EntityState.Added;
        db.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Merged meter", UtilityType.Electricity, mergedDevice, "energy", "kWh",
            MeasurementKind.CumulativeCounter, null, null, true, null, At));
        db.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Kept meter", UtilityType.Electricity, offlineDevice, "energy", "kWh",
            MeasurementKind.CumulativeCounter, null, null, true, null, At));
        db.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Live meter", UtilityType.Electricity, onlineDevice, "energy", "kWh",
            MeasurementKind.CumulativeCounter, null, null, true, null, At));
        await db.SaveChangesAsync();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(At);
        var service = new UtilityMeterService(db, clock, TestAccessContexts.Create(db), Substitute.For<IDeviceModelRevalidator>(), Guard(db));

        var meters = await service.GetMetersAsync(Guid.NewGuid());

        meters.Single(meter => meter.Name == "Kept meter").SourceDeviceAvailable.Should().BeFalse();
        meters.Single(meter => meter.Name == "Live meter").SourceDeviceAvailable.Should().BeTrue();
        meters.Single(meter => meter.Name == "Merged meter").SourceDeviceAvailable.Should().BeTrue("one of its two sources is online");
    }

    private static PluginDeletionMeterSourceGuard Guard(Reeve.Infrastructure.Persistence.ReeveDbContext db) =>
        new(db, new Lazy<Reeve.Cluster.IClusterSlots>(() => Substitute.For<Reeve.Cluster.IClusterSlots>()));
}
