using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed class ConsumptionCalculationPagingTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0)]
    [InlineData(40)]
    public async Task Every_sample_is_read_exactly_once_across_page_boundaries(int tiedAroundBoundary)
    {
        const int Rows = 10_001;
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO telemetry.device_telemetry ("Id", logical_device_id, "RecordedAtUtc", "MetricName", "NumericValue", "Quality")
            SELECT gen_random_uuid(), {deviceId}::uuid,
                   {Start}::timestamptz + make_interval(secs => CASE WHEN abs(g - 10000) < {tiedAroundBoundary} THEN 10000 ELSE g END),
                   'delta', 1, 'normal'
            FROM generate_series(0, {Rows - 1}) g
            """);

        var meter = new UtilityMeter(Guid.NewGuid(), "Meter", UtilityType.Electricity, deviceId, "delta", "kWh",
            MeasurementKind.DeltaUsage, null, null, true, null, Start);
        var service = new ConsumptionCalculationService(db, TimeProvider.System);

        var samples = await service.GetSamplesAsync(meter, Start, Start.AddDays(1), CancellationToken.None);
        var usage = service.Calculate(samples, meter.MeasurementKind, meter.Unit);

        samples.Should().HaveCount(Rows, "a page boundary neither repeats nor skips a row");
        usage.RawValue.Should().Be(Rows, "each one-unit delta is billed exactly once");
        samples.Select(s => s.RecordedAtUtc).Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task A_range_denser_than_the_raw_budget_is_read_at_hour_resolution_and_bills_the_same()
    {
        var rows = HourlyReadPlan.MaxRawSamplesPerMeter + 7_200;
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO telemetry.device_telemetry ("Id", logical_device_id, "RecordedAtUtc", "MetricName", "NumericValue", "Quality")
            SELECT gen_random_uuid(), {deviceId}::uuid, {Start}::timestamptz + make_interval(secs => g), 'delta', 1, 'normal'
            FROM generate_series(0, {rows - 1}) g
            """);
        await db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");

        var meter = new UtilityMeter(Guid.NewGuid(), "Meter", UtilityType.Electricity, deviceId, "delta", "kWh",
            MeasurementKind.DeltaUsage, null, null, true, null, Start);
        var service = new ConsumptionCalculationService(db, TimeProvider.System);
        var from = Start.AddMinutes(30);
        var to = Start.AddSeconds(rows);

        var samples = await service.GetSamplesAsync(meter, from, to, CancellationToken.None);

        samples.Count.Should().BeLessThan(10_000, "whole hours come from the hourly aggregate, not as raw samples");
        service.Calculate(samples, meter.MeasurementKind, meter.Unit).RawValue
            .Should().Be((to - from).TotalSeconds, "the raw head, the aggregated hours and the raw tail add up to every sample");
        samples.Select(s => s.RecordedAtUtc).Should().BeInAscendingOrder();
    }

    [Theory]
    [InlineData(MeasurementKind.DeltaUsage, 0)]
    [InlineData(MeasurementKind.InstantaneousPower, 0)]
    [InlineData(MeasurementKind.DeltaUsage, 30)]
    [InlineData(MeasurementKind.InstantaneousPower, 30)]
    public async Task History_older_than_the_raw_samples_is_read_from_the_hourly_aggregate(MeasurementKind kind, int edgeMinutes)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO telemetry.device_telemetry ("Id", logical_device_id, "RecordedAtUtc", "MetricName", "NumericValue", "Quality")
            SELECT gen_random_uuid(), {deviceId}::uuid, {Start}::timestamptz + make_interval(mins => g), 'metric', 600, 'normal'
            FROM generate_series(0, 4 * 24 * 60 - 1) g
            """);
        await db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM telemetry.device_telemetry WHERE logical_device_id = {deviceId}::uuid AND "RecordedAtUtc" < {Start.AddDays(2)}::timestamptz
            """);

        var unit = kind == MeasurementKind.DeltaUsage ? "kWh" : "W";
        var meter = new UtilityMeter(Guid.NewGuid(), "Meter", UtilityType.Electricity, deviceId, "metric", unit,
            kind, null, null, true, null, Start);
        var service = new ConsumptionCalculationService(db, TimeProvider.System);

        var from = Start.AddMinutes(edgeMinutes);
        var to = Start.AddDays(4).AddMinutes(-edgeMinutes);
        var samples = await service.GetSamplesAsync(meter, from, to, CancellationToken.None);
        var usage = service.Calculate(samples, kind, unit).NormalizedValue;

        var expected = kind == MeasurementKind.DeltaUsage
            ? (4 * 24 * 60 - edgeMinutes) * 600.0
            : (to - from).TotalHours * 0.6;
        usage.Should().BeApproximately(expected, expected * 0.001, "the dropped first two days still count, from the hourly aggregate");
        samples.Select(s => s.RecordedAtUtc).Should().BeInAscendingOrder();
    }
}
