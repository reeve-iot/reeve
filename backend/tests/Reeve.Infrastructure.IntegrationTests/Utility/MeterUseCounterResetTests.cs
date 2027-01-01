using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed class MeterUseCounterResetTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);

    private static async Task<UsageResult> UsageOverAsync(params (int Minute, double Value)[] readings)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, Guid.NewGuid(), "0xRESET", "Meter", "Outlet", null, DeviceAvailability.Online, Start);
        db.TelemetrySamples.AddRange(readings.Select(reading => new TelemetrySample(
            Guid.NewGuid(), device.Id, Start.AddMinutes(reading.Minute), "energy", reading.Value, null, null, null, "normal")));
        var meter = new UtilityMeter(Guid.NewGuid(), "Meter", UtilityType.Electricity, device.Id, "energy", "kWh",
            MeasurementKind.CumulativeCounter, null, null, true, null, Start);
        db.UtilityMeters.Add(meter);
        var clock = new FakeTimeProvider(Start.AddDays(2));
        await StoredHours.FillAsync(db, clock);
        return await StoredHours.UseAsync(db, clock, meter, Start, Start.AddDays(1));
    }

    [Fact]
    public async Task A_reset_inside_the_window_bills_the_use_after_it_and_raises_the_flag()
    {
        var usage = await UsageOverAsync((-60, 600), (60, 610), (120, 5), (180, 12));

        usage.NormalizedValue.Should().BeApproximately(10 + 5 + 7, 1e-9);
        usage.Flags.Should().Contain(UsageQualityFlag.CounterResetDetected);
    }

    [Fact]
    public async Task A_small_dip_is_not_billed_and_does_not_raise_the_flag()
    {
        var usage = await UsageOverAsync((-60, 600), (60, 610), (120, 600), (180, 615));

        usage.NormalizedValue.Should().BeApproximately(10 + 0 + 15, 1e-9);
        usage.Flags.Should().NotContain(UsageQualityFlag.CounterResetDetected);
    }
}
