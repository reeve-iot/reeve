using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed class CounterHourlyBaselineTests
{
    private static readonly DateTimeOffset Day = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private static TelemetrySample Numeric(Guid deviceId, string metric, int minute, double value) =>
        new(Guid.NewGuid(), deviceId, Day.AddMinutes(minute), metric, value, null, null, "watt_hour", "normal");

    [Fact]
    public async Task Each_series_gets_its_own_newest_row_at_or_before_the_cutoff_and_a_series_without_rows_is_absent()
    {
        await using var db = TestDbContextFactory.Create(nameof(Each_series_gets_its_own_newest_row_at_or_before_the_cutoff_and_a_series_without_rows_is_absent) + Guid.NewGuid());
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "0xBASE1", "Meter", "Outlet", null, DeviceAvailability.Online, Day);
        db.TelemetrySamples.AddRange(
            Numeric(device.Id, "energy", 30, 1000), Numeric(device.Id, "energy", 90, 1100), Numeric(device.Id, "energy", 150, 1250),
            Numeric(device.Id, "energy_b", 30, 500), Numeric(device.Id, "energy_late", 190, 700));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");
        var queries = new DeviceTelemetryHourlyQueries(db);
        var cutoff = Day.AddHours(1);

        var rows = await queries.GetLastAtOrBeforeAsync([(device.Id, "energy"), (device.Id, "energy_b"), (device.Id, "energy_missing"), (device.Id, "energy_late")], cutoff);

        rows.Should().HaveCount(2, "a series with no row, and one whose rows all start after the cutoff, are absent");
        var energy = rows.Single(r => r.MetricName == "energy");
        energy.Bucket.Should().Be(cutoff, "the hour after the cutoff is not read");
        energy.Max.Should().Be(1100);
        var energyB = rows.Single(r => r.MetricName == "energy_b");
        energyB.Bucket.Should().Be(Day, "each series answers with its own newest row");
        energyB.Max.Should().Be(500);

        var single = await queries.GetLastAtOrBeforeAsync([(device.Id, "energy")], Day.AddHours(5));
        single.Single().Max.Should().Be(1250);
        (await queries.GetLastAtOrBeforeAsync([(device.Id, "energy_missing")], cutoff)).Should().BeEmpty();
    }
}
