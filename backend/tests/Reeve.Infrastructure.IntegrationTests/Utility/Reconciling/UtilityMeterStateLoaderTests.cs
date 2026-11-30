using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Utility.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class UtilityMeterStateLoaderTests
{
    [Fact]
    public async Task Loads_only_delta_usage_meters()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Loads_only_delta_usage_meters)}-{Guid.NewGuid():N}");
        var deviceId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Sensor", "Meter source", null,
            new DeviceSource(pluginId, "meter-source", "Sensor", "test", now), now));
        db.UtilityMeters.AddRange(
            new UtilityMeter(Guid.NewGuid(), "Delta", UtilityType.Electricity, deviceId, "energy", "kWh", MeasurementKind.DeltaUsage, null, null, true, null, now),
            new UtilityMeter(Guid.NewGuid(), "Counter", UtilityType.Electricity, deviceId, "total", "kWh", MeasurementKind.CumulativeCounter, null, null, true, null, now));
        await db.SaveChangesAsync();

        var rows = await UtilityMeterStateLoader.LoadAsync(db, CancellationToken.None);

        rows.Should().ContainSingle().Which.Should().Be((deviceId, "energy"));
    }
}
