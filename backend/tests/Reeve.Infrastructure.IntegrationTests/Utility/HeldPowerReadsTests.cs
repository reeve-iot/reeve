using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Utility.Hours;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Serialization;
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

    private FakeTimeProvider clock = new(Day.AddHours(14));

    private ReeveDbContext db = null!;

    public async ValueTask InitializeAsync() => db = await TestDbContextFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await db.DisposeAsync();

    [Fact]
    public async Task A_value_that_has_not_changed_for_days_counts_until_now_in_the_total_the_buckets_the_cost_and_the_preview()
    {
        var meter = await MeterOf(DeviceAvailability.Online, lastReport: Day.AddHours(-70));
        Seed(meter, (-72, 500));
        var plan = await RatePlan(perKwh: 2);
        await StoredHours.FillAsync(db, clock);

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

    [Theory]
    [InlineData(9.1, 0)]
    [InlineData(14, 0.25)]
    public async Task A_reading_after_the_period_in_the_same_hour_reaches_back_only_once_the_hour_is_stored(double nowHour, double expectedKwh)
    {
        clock = new FakeTimeProvider(Day.AddHours(nowHour));
        var meter = await MeterOf(DeviceAvailability.Online, lastReport: Day.AddHours(13));
        Seed(meter, (-10, 0), (8.75, 2000));
        await RefreshHours();

        (await Usage(meter, 6, 8.5)).NormalizedValue.Should().BeApproximately(expectedKwh, 1e-9);
    }

    [Fact]
    public async Task A_period_that_has_not_begun_has_no_use()
    {
        var meter = await MeterOf(DeviceAvailability.Online, lastReport: Day);
        Seed(meter, (-72, 500));

        (await Usage(meter, 15, 24)).NormalizedValue.Should().Be(0);
    }

    [Theory]
    [InlineData(true, 5)]
    [InlineData(false, 1)]
    public async Task The_last_value_counts_past_its_reading_only_while_an_online_device_still_holds_it(bool stillReportsPower, double expectedKwh)
    {
        var meter = await MeterOf(DeviceAvailability.Online, lastReport: Day.AddHours(13), reportsPower: stillReportsPower);
        Seed(meter, (-72, 0), (4, 500), (6, 499.9999));

        (await Usage(meter, 0, 24)).NormalizedValue.Should().BeApproximately(expectedKwh, 0.001);
    }

    [Theory]
    [InlineData(3600, 1200, 0, 0)]
    [InlineData(3600, 1200, 1200, 300)]
    [InlineData(24 * 3600, 8 * 3600 + 300, 1200, 300)]
    public async Task A_dense_series_weighs_every_reading_by_the_time_it_held(
        int cycleSeconds, int drawingSeconds, int startSecond, double idleWatts)
    {
        const int Days = 7;
        var cycles = Days * 24 * 3600 / cycleSeconds;
        clock.SetUtcNow(Day.AddDays(Days + 1));
        var meter = await MeterOf(DeviceAvailability.Online, lastReport: Day);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO telemetry.device_telemetry ("Id", logical_device_id, "RecordedAtUtc", "MetricName", "NumericValue", "Quality")
            SELECT gen_random_uuid(), {meter.SourceDeviceId}::uuid, {Day}::timestamptz + make_interval(secs => c * {cycleSeconds} + {startSecond} + s),
                   {meter.SourceProperty}, CASE WHEN s = {drawingSeconds} THEN {idleWatts} WHEN s % 2 = 0 THEN 1000 ELSE 2000 END, 'normal'
            FROM generate_series(0, {cycles - 1}) c, generate_series(0, {drawingSeconds}) s
            """);
        await RefreshHours();

        var result = await Usage(meter, 0, Days * 24 + startSecond / 3600.0);

        result.NormalizedValue.Should().BeApproximately(
            cycles * (drawingSeconds * 1.5 + (cycleSeconds - drawingSeconds) * idleWatts / 1000) / 3600, 0.001);
        result.Flags.Should().Equal(UsageQualityFlag.Ok);
    }

    [Fact]
    public async Task The_value_of_an_offline_device_ends_at_its_last_report_also_in_a_dense_series()
    {
        const int Readings = 201_000;
        clock.SetUtcNow(Day.AddDays(4));
        var meter = await MeterOf(DeviceAvailability.Offline, lastReport: Day.AddSeconds(Readings + 60));
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO telemetry.device_telemetry ("Id", logical_device_id, "RecordedAtUtc", "MetricName", "NumericValue", "Quality")
            SELECT gen_random_uuid(), {meter.SourceDeviceId}::uuid, {Day}::timestamptz + make_interval(secs => s), {meter.SourceProperty}, 1000, 'normal'
            FROM generate_series(0, {Readings}) s
            """);
        await RefreshHours();

        (await Usage(meter, 0, 96)).NormalizedValue.Should().BeApproximately((Readings + 60) / 3600.0, 1e-6);
    }

    [Theory]
    [InlineData(10.0 + 1 / 6.0, 10.0 + 5 / 6.0, 4.0 / 3)]
    [InlineData(0, 10.5, 1)]
    public async Task A_period_whose_raw_readings_are_gone_counts_the_hour_it_ends_inside(double fromHour, double toHour, double expectedKwh)
    {
        var meter = await MeterOf(DeviceAvailability.Online, lastReport: Day);
        Seed(meter, [.. Enumerable.Range(0, 10).Select(hour => ((double)hour, 0.0)), (10, 2000), (72, 0)]);
        await RefreshHours();
        await db.TelemetrySamples.Where(s => s.RecordedAtUtc < Day.AddDays(1)).ExecuteDeleteAsync();
        clock.SetUtcNow(Day.AddDays(120));

        (await Usage(meter, fromHour, toHour)).NormalizedValue.Should().BeApproximately(expectedKwh, 1e-6);
    }

    [Fact]
    public async Task Raw_readings_whose_hours_were_never_averaged_count_between_the_averaged_and_the_measured_hours()
    {
        const int RawFromHour = 10;
        const int Hours = 72;
        clock.SetUtcNow(Day.AddHours(Hours));
        var meter = await MeterOf(DeviceAvailability.Online, lastReport: Day);
        Seed(meter, [.. Enumerable.Range(0, RawFromHour).Select(hour => ((double)hour, 1000.0))]);
        await RefreshHours();
        await db.TelemetrySamples.ExecuteDeleteAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO telemetry.device_telemetry ("Id", logical_device_id, "RecordedAtUtc", "MetricName", "NumericValue", "Quality")
            SELECT gen_random_uuid(), {meter.SourceDeviceId}::uuid, {Day.AddHours(RawFromHour)}::timestamptz + make_interval(secs => s), {meter.SourceProperty}, 2000, 'normal'
            FROM generate_series(0, {(Hours - RawFromHour) * 3600 - 1}) s
            """);
        await db.Database.ExecuteSqlAsync($"CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', {Day.AddHours(RawFromHour + 6)}::timestamptz, NULL);");

        var result = await Usage(meter, 0, Hours);

        result.NormalizedValue.Should().BeApproximately(RawFromHour + (Hours - RawFromHour) * 2, 1e-6);
        result.Flags.Should().Equal(UsageQualityFlag.PartialEstimate);
    }

    [Fact]
    public async Task The_value_of_an_offline_source_ends_at_its_last_report_while_another_source_without_it_is_online()
    {
        var meter = await MeterOf(DeviceAvailability.Offline, lastReport: Day.AddHours(10));
        var device = await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == meter.SourceDeviceId);
        var other = new DeviceSource(device.Sources.Single().PluginInstanceId, "0xSWITCH", "Outlet", null, Day);
        device.AttachSource(other, Day);
        db.DeviceSources.Add(other);
        db.DeviceCurrentStates.Add(StateOf(other.Id, device.Id, Day.AddHours(13), reportsPower: false));
        Seed(meter, (-72, 500));

        (await Usage(meter, 0, 24)).NormalizedValue.Should().BeApproximately(5, 1e-9);
    }

    private TariffEvaluationService Tariff() =>
        new(new FormulaEngine(), new ScheduledCoefficientResolver(), HomeConfigs.Default, clock, NullLogger<TariffEvaluationService>.Instance);

    private UtilityAggregationService Aggregation() =>
        new(db, StoredHours.Reader(db, clock), Tariff(), new CounterUseAgreementTests.PermissiveFilter(db), HomeConfigs.Default);

    private UtilityPreviewService Preview() =>
        new(db, Tariff(), StoredHours.Reader(db, clock), new FormulaEngine(), new CounterUseAgreementTests.PermissiveFilter(db));

    private async Task<UsageResult> Usage(UtilityMeter meter, double fromHour, double toHour)
    {
        await StoredHours.FillAsync(db, clock);
        return await StoredHours.UseAsync(db, clock, meter, Day.AddHours(fromHour), Day.AddHours(toHour));
    }

    private async Task RefreshHours()
    {
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");
    }

    private async Task<UtilityMeter> MeterOf(DeviceAvailability availability, DateTimeOffset lastReport, bool reportsPower = true)
    {
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, Guid.NewGuid(), "0xPLUG", "Plug", "Outlet", null, availability, Day.AddDays(-10));
        db.DeviceCurrentStates.Add(StateOf(device.Sources.Single().Id, device.Id, lastReport, reportsPower));
        var meter = new UtilityMeter(Guid.NewGuid(), "Plug", Domain.Entities.UtilityType.Electricity, device.Id, "outlet.power.power", "W",
            MeasurementKind.InstantaneousPower, null, null, true, null, Day);
        db.UtilityMeters.Add(meter);
        await db.SaveChangesAsync();
        return meter;
    }

    private static DeviceCurrentState StateOf(Guid sourceId, Guid deviceId, DateTimeOffset lastReport, bool reportsPower)
    {
        var state = JsonSerializer.SerializeToDocument<OutletDevice>(
            new OutletDevice(deviceId, "0xPLUG", "Plug", true, lastReport, [new OutletChannel(1, true)], reportsPower ? new PowerSpec(Power: 500) : null),
            JsonSerializerOptionsDefaults.CanonicalWire);
        return new DeviceCurrentState(sourceId, JsonDocument.Parse("{}"), lastReport, lastSeenAtUtc: Day.AddHours(13), typedStateJson: state);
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
