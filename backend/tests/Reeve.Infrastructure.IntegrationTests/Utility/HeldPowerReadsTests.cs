using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Utility;
using MeasurementKind = Reeve.Domain.Entities.MeasurementKind;
using TariffMode = Reeve.Domain.Entities.TariffMode;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed class HeldPowerReadsTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Day = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider clock = new(Day.AddHours(14));

    private ReeveDbContext db = null!;

    public async ValueTask InitializeAsync() => db = await TestDbContextFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await db.DisposeAsync();

    [Fact]
    public async Task A_value_that_has_not_changed_for_days_counts_until_now_in_the_total_the_buckets_the_cost_and_the_preview()
    {
        var meter = await MeterOf(DeviceAvailability.Online, lastReport: Day.AddHours(-70));
        Seed(meter, (-72, 500));
        var plan = await RatePlan(perKwh: 2);

        var response = await Aggregation().GetAggregationAsync(Guid.NewGuid(), new UtilityAggregationRequest(
            ["Electricity"], [meter.Id], null, null, plan.Id, Day, Day.AddDays(1), UtilityGranularity.Hour, UtilityGroupBy.Meter, false));
        var preview = await Preview().HistoricalPreviewAsync(Guid.NewGuid(),
            new HistoricalSensorPreviewRequest(meter.Id, null, null, false, Day, Day.AddDays(1), plan.Id));

        var row = response.Rows.Single();
        row.Usage.Should().BeApproximately(7, 1e-9);
        row.EstimatedVariableCost.Should().BeApproximately(14, 1e-9);
        row.QualityWarnings.Should().BeEmpty();
        response.TimeSeries.Select(p => Math.Round(p.Usage, 9)).Should().Equal(Enumerable.Range(0, 24).Select(hour => hour < 14 ? 0.5 : 0));
        preview.TotalUsage.Should().BeApproximately(7, 1e-9);
        preview.EstimatedCost.Should().BeApproximately(14, 1e-9);
        preview.DataQuality.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task The_value_of_an_offline_device_counts_until_its_last_report()
    {
        var meter = await MeterOf(DeviceAvailability.Offline, lastReport: Day.AddHours(10));
        Seed(meter, (-72, 500));

        (await Usage(meter, 0, 24)).NormalizedValue.Should().BeApproximately(5, 1e-9);
        (await Usage(meter, 11, 24)).NormalizedValue.Should().Be(0);
    }

    [Fact]
    public async Task A_device_that_came_back_with_another_value_is_billed_for_the_whole_silence()
    {
        var meter = await MeterOf(DeviceAvailability.Online, lastReport: Day.AddHours(13));
        Seed(meter, (1, 2000), (13, 0));

        (await Usage(meter, 0, 24)).NormalizedValue.Should().BeApproximately(24, 1e-9);
    }

    [Fact]
    public async Task A_reading_after_the_period_in_the_same_hour_does_not_reach_back_into_it()
    {
        var meter = await MeterOf(DeviceAvailability.Online, lastReport: Day.AddHours(13));
        Seed(meter, (-10, 0), (8.75, 2000));
        await RefreshHours();

        (await Usage(meter, 6, 8.5)).NormalizedValue.Should().Be(0);
    }

    [Fact]
    public async Task A_period_that_has_not_begun_has_no_use()
    {
        var meter = await MeterOf(DeviceAvailability.Online, lastReport: Day);
        Seed(meter, (-72, 500));

        (await Usage(meter, 15, 24)).NormalizedValue.Should().Be(0);
    }

    [Fact]
    public async Task Hours_without_a_reading_hold_the_last_one_when_the_range_is_too_dense_to_read_raw()
    {
        const int Days = 7;
        const int ReadingsPerDay = 8 * 3600;
        (Days * ReadingsPerDay).Should().BeGreaterThan(HourlyReadPlan.MaxRawSamplesPerMeter);
        clock.SetUtcNow(Day.AddDays(Days + 1));
        var meter = await MeterOf(DeviceAvailability.Online, lastReport: Day);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO telemetry.device_telemetry ("Id", logical_device_id, "RecordedAtUtc", "MetricName", "NumericValue", "Quality")
            SELECT gen_random_uuid(), {meter.SourceDeviceId}::uuid, {Day}::timestamptz + make_interval(days => d, secs => s),
                   {meter.SourceProperty}, CASE WHEN s = {ReadingsPerDay - 1} THEN 0 WHEN s % 2 = 0 THEN 1000 ELSE 2000 END, 'normal'
            FROM generate_series(0, {Days - 1}) d, generate_series(0, {ReadingsPerDay - 1}) s
            """);
        await RefreshHours();

        var result = await Usage(meter, 0, Days * 24);

        result.NormalizedValue.Should().BeApproximately(Days * 8 * 1.5, 0.01);
        result.Flags.Should().Equal(UsageQualityFlag.Ok);
    }

    private ConsumptionCalculationService Consumption() => new(db, clock);

    private TariffEvaluationService Tariff() =>
        new(Consumption(), new FormulaEngine(), new ScheduledCoefficientResolver(), HomeConfigs.Default, NullLogger<TariffEvaluationService>.Instance);

    private UtilityAggregationService Aggregation() =>
        new(db, Consumption(), Tariff(), new CounterUseAgreementTests.PermissiveFilter(db), HomeConfigs.Default);

    private UtilityPreviewService Preview() =>
        new(db, Tariff(), Consumption(), new FormulaEngine(), new CounterUseAgreementTests.PermissiveFilter(db));

    private async Task<UsageResult> Usage(UtilityMeter meter, double fromHour, double toHour)
    {
        await db.SaveChangesAsync();
        return await Consumption().CalculateAsync(meter, Day.AddHours(fromHour), Day.AddHours(toHour), CancellationToken.None);
    }

    private async Task RefreshHours()
    {
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");
    }

    private async Task<UtilityMeter> MeterOf(DeviceAvailability availability, DateTimeOffset lastReport)
    {
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, Guid.NewGuid(), "0xPLUG", "Plug", "Outlet", null, availability, Day.AddDays(-10));
        db.DeviceCurrentStates.Add(new DeviceCurrentState(device.Sources.Single().Id, JsonDocument.Parse("{}"), lastReport, lastReport));
        var meter = new UtilityMeter(Guid.NewGuid(), "Plug", Domain.Entities.UtilityType.Electricity, device.Id, "power", "W",
            MeasurementKind.InstantaneousPower, null, null, true, null, Day);
        db.UtilityMeters.Add(meter);
        await db.SaveChangesAsync();
        return meter;
    }

    private void Seed(UtilityMeter meter, params (double Hour, double Watts)[] readings) =>
        db.TelemetrySamples.AddRange(readings.Select(r => new TelemetrySample(
            Guid.NewGuid(), meter.SourceDeviceId, Day.AddHours(r.Hour), meter.SourceProperty, r.Watts, null, null, "W", "normal")));

    private async Task<TariffPlan> RatePlan(double perKwh)
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Rate", Domain.Entities.UtilityType.Electricity, "PLN", null, null, 1, TariffMode.AdvancedFormula, Day);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0"));
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "usage", TariffVariableKind.MeasuredUsage, "kWh", null, null));
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "rate", TariffVariableKind.Constant, "PLN/kWh", perKwh, null));
        db.TariffPlans.Add(plan);
        await db.SaveChangesAsync();
        return plan;
    }
}
