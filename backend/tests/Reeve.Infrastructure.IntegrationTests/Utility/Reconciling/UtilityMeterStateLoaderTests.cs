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
    public async Task Loads_every_meter_and_indexes_only_the_delta_usage_ones()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Loads_every_meter_and_indexes_only_the_delta_usage_ones)}-{Guid.NewGuid():N}");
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

        rows.Select(row => (row.DeviceId, row.Property, row.Kind)).Should().BeEquivalentTo(
        [
            (deviceId, "energy", MeasurementKind.DeltaUsage),
            (deviceId, "total", MeasurementKind.CumulativeCounter)
        ]);
        UtilityMeterState.Of(rows).Series.Should().Equal((deviceId, "energy"));
    }
}
