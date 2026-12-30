using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed class ConsumptionCalculationCounterResetTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);

    private static async Task<UsageResult> UsageOverAsync(params (int Minute, double Value)[] readings)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var deviceId = Guid.NewGuid();
        foreach (var (minute, value) in readings)
        {
            var at = Start.AddMinutes(minute);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO telemetry.device_telemetry ("Id", logical_device_id, "RecordedAtUtc", "MetricName", "NumericValue", "Quality")
                VALUES (gen_random_uuid(), {deviceId}::uuid, {at}::timestamptz, 'energy', {value}, 'normal')
                """);
        }

        var meter = new UtilityMeter(Guid.NewGuid(), "Meter", UtilityType.Electricity, deviceId, "energy", "kWh",
            MeasurementKind.CumulativeCounter, null, null, true, null, Start);
        var service = new ConsumptionCalculationService(db, TimeProvider.System);
        return await service.CalculateAsync(meter, Start, Start.AddDays(1), CancellationToken.None);
    }

    [Fact]
    public async Task A_reset_inside_the_window_bills_the_use_after_it_and_raises_the_flag()
    {
        var usage = await UsageOverAsync((-60, 600), (60, 610), (120, 5), (180, 12));

        usage.RawValue.Should().BeApproximately(10 + 5 + 7, 1e-9);
        usage.Flags.Should().Contain(UsageQualityFlag.CounterResetDetected);
    }

    [Fact]
    public async Task A_small_dip_is_not_billed_and_does_not_raise_the_flag()
    {
        var usage = await UsageOverAsync((-60, 600), (60, 610), (120, 600), (180, 615));

        usage.RawValue.Should().BeApproximately(10 + 0 + 15, 1e-9);
        usage.Flags.Should().NotContain(UsageQualityFlag.CounterResetDetected);
    }
}
