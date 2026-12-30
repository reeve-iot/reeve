using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Utility;
using MeasurementKind = Reeve.Domain.Entities.MeasurementKind;
using TariffMode = Reeve.Domain.Entities.TariffMode;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed class UsageResultPinTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Day = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
    private ReeveDbContext db = null!;

    public async ValueTask InitializeAsync() => db = await TestDbContextFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await db.DisposeAsync();

    [Fact]
    public async Task Delta_without_samples_reports_missing_samples_and_the_normalised_unit()
    {
        var result = await Window(Meter(MeasurementKind.DeltaUsage, "Wh"), Day, Day.AddHours(1));

        result.Flags.Should().Equal(UsageQualityFlag.MissingSamples);
        (result.RawValue, result.NormalizedValue, result.NormalizedUnit).Should().Be((0, 0, "kWh"));
    }

    [Fact]
    public async Task Delta_one_sample_is_its_value_and_ok()
    {
        var meter = Meter(MeasurementKind.DeltaUsage, "kWh");
        Seed(meter, (60, 2.5));

        var result = await Window(meter, Day, Day.AddHours(2));

        result.Flags.Should().Equal(UsageQualityFlag.Ok);
        result.RawValue.Should().Be(2.5);
    }

    [Fact]
    public async Task Delta_sums_negative_values_and_ignores_other_series_and_non_numeric_rows()
    {
        var meter = Meter(MeasurementKind.DeltaUsage, "Wh");
        Seed(meter, (60, 5000), (120, -2000), (180, 4000));
        Seed(Meter(MeasurementKind.DeltaUsage, "Wh"), (90, 99999));
        db.TelemetrySamples.Add(new TelemetrySample(Guid.NewGuid(), meter.SourceDeviceId, Day.AddSeconds(95), "other", 99999, null, null, null, "normal"));
        db.TelemetrySamples.Add(new TelemetrySample(Guid.NewGuid(), meter.SourceDeviceId, Day.AddSeconds(100), meter.SourceProperty, null, "text", null, null, "normal"));
        await db.SaveChangesAsync();

        var result = await Window(meter, Day, Day.AddDays(1));

        result.RawValue.Should().Be(7000);
        result.NormalizedValue.Should().Be(7);
        result.NormalizedUnit.Should().Be("kWh");
        result.Flags.Should().Equal(UsageQualityFlag.Ok);
    }

    [Fact]
    public async Task Window_is_closed_at_from_and_open_at_to()
    {
        var meter = Meter(MeasurementKind.DeltaUsage, "kWh");
        Seed(meter, (-1, 100), (0, 1), (30, 2), (60, 1000));

        var result = await Window(meter, Day, Day.AddMinutes(60));

        result.RawValue.Should().Be(3, "the sample at 'from' counts, the one at 'to' does not");
    }

    [Fact]
    public async Task Delta_in_an_unknown_unit_is_raw_and_unsupported()
    {
        var meter = Meter(MeasurementKind.DeltaUsage, "flux");
        Seed(meter, (1, 2), (2, 3));

        var result = await Window(meter, Day, Day.AddHours(1));

        result.Flags.Should().Equal(UsageQualityFlag.UnsupportedConversion);
        (result.RawValue, result.NormalizedValue, result.NormalizedUnit).Should().Be((5, 5, "flux"));
    }

    [Fact]
    public async Task Power_without_samples_reports_missing_samples_in_kwh()
    {
        var result = await Window(Meter(MeasurementKind.InstantaneousPower, "W"), Day, Day.AddHours(1));

        result.Flags.Should().Equal(UsageQualityFlag.MissingSamples);
        result.NormalizedUnit.Should().Be("kWh");
    }

    [Theory]
    [InlineData("W")]
    [InlineData("kW")]
    public async Task Power_with_one_sample_is_sparse_and_partial_whatever_the_unit(string unit)
    {
        var meter = Meter(MeasurementKind.InstantaneousPower, unit);
        Seed(meter, (10, 500));

        var result = await Window(meter, Day, Day.AddHours(1));

        result.Flags.Should().Equal(UsageQualityFlag.SparseSamples, UsageQualityFlag.PartialEstimate);
        (result.RawValue, result.NormalizedValue, result.NormalizedUnit).Should().Be((0, 0, "kWh"));
    }

    [Fact]
    public async Task Power_integrates_by_the_trapezoid_rule_in_watt_hours()
    {
        var meter = Meter(MeasurementKind.InstantaneousPower, "W");
        Seed(meter, (0, 0), (30, 1000), (60, 400));

        var result = await Window(meter, Day, Day.AddHours(2));

        result.RawValue.Should().BeApproximately(600, 1e-9);
        result.NormalizedValue.Should().BeApproximately(0.6, 1e-12);
        result.Flags.Should().Equal(UsageQualityFlag.Ok);
    }

    [Fact]
    public async Task Power_reported_only_on_change_is_carried_across_a_window_without_readings()
    {
        var meter = Meter(MeasurementKind.InstantaneousPower, "W");
        Seed(meter, (-30, 1000), (90, 1000));

        var result = await Window(meter, Day, Day.AddHours(1));

        result.RawValue.Should().BeApproximately(1000, 1e-9);
        result.Flags.Should().Equal(UsageQualityFlag.Ok);
    }

    [Fact]
    public async Task Power_is_interpolated_to_the_window_edges_from_the_readings_around_it()
    {
        var meter = Meter(MeasurementKind.InstantaneousPower, "W");
        Seed(meter, (-30, 0), (30, 1200), (90, 1200));

        var result = await Window(meter, Day, Day.AddHours(1));

        result.RawValue.Should().BeApproximately((600 + 1200) / 2.0 * 0.5 + 1200 * 0.5, 1e-9);
    }

    [Fact]
    public async Task Power_gap_of_exactly_two_hours_is_dense_and_one_second_more_is_sparse()
    {
        var dense = Meter(MeasurementKind.InstantaneousPower, "W");
        Seed(dense, (0, 1000), (120, 1000));
        var sparse = Meter(MeasurementKind.InstantaneousPower, "W");
        Seed(sparse, (0, 1000));
        db.TelemetrySamples.Add(new TelemetrySample(Guid.NewGuid(), sparse.SourceDeviceId, Day.AddHours(2).AddSeconds(1), sparse.SourceProperty, 1000, null, null, null, "normal"));
        await db.SaveChangesAsync();

        var denseResult = await Window(dense, Day, Day.AddDays(1));
        var sparseResult = await Window(sparse, Day, Day.AddDays(1));

        denseResult.Flags.Should().Equal(UsageQualityFlag.Ok);
        denseResult.RawValue.Should().BeApproximately(2000, 1e-9);
        sparseResult.Flags.Should().Equal(UsageQualityFlag.SparseSamples, UsageQualityFlag.PartialEstimate);
        sparseResult.RawValue.Should().BeApproximately(1000 * (2 + 1.0 / 3600), 1e-9, "the sparse estimate is still integrated");
    }

    [Fact]
    public async Task Power_in_a_unit_that_is_not_power_reports_zero_unsupported_from_two_samples_on()
    {
        var meter = Meter(MeasurementKind.InstantaneousPower, "kW");
        Seed(meter, (0, 1), (10, 1));

        var result = await Window(meter, Day, Day.AddHours(1));

        result.Flags.Should().Equal(UsageQualityFlag.UnsupportedConversion);
        (result.RawValue, result.NormalizedValue, result.NormalizedUnit).Should().Be((0, 0, "kWh"));
    }

    [Theory]
    [InlineData("W")]
    [InlineData("watt")]
    [InlineData("Watt")]
    public async Task Power_accepts_the_symbol_and_the_canonical_power_tokens(string unit)
    {
        var meter = Meter(MeasurementKind.InstantaneousPower, unit);
        Seed(meter, (0, 1000), (60, 1000));

        var result = await Window(meter, Day, Day.AddHours(2));

        result.RawValue.Should().BeApproximately(1000, 1e-9);
        result.NormalizedValue.Should().BeApproximately(1.0, 1e-12);
        result.Flags.Should().Equal(UsageQualityFlag.Ok);
    }

    [Theory]
    [InlineData("kW")]
    [InlineData("MW")]
    [InlineData("Wh")]
    [InlineData("kWh")]
    [InlineData("m3")]
    public async Task Power_in_any_other_unit_is_zero_and_unsupported_without_a_sparse_flag(string unit)
    {
        var meter = Meter(MeasurementKind.InstantaneousPower, unit);
        Seed(meter, (0, 1000), (60, 1000));

        var result = await Window(meter, Day, Day.AddHours(2));

        result.Flags.Should().Equal(UsageQualityFlag.UnsupportedConversion);
        (result.RawValue, result.NormalizedValue).Should().Be((0, 0));
    }

    [Fact]
    public async Task Power_with_a_sparse_gap_keeps_one_pair_of_flags_when_the_gap_heuristic_agrees()
    {
        var meter = Meter(MeasurementKind.InstantaneousPower, "W");
        Seed(meter, (0, 100), (1, 100), (2, 100), (3, 100), (153, 100), (313, 100), (483, 100), (663, 100));

        var result = await Window(meter, Day, Day.AddDays(1));

        result.Flags.Should().Equal(UsageQualityFlag.SparseSamples, UsageQualityFlag.PartialEstimate);
    }

    [Theory]
    [InlineData(new[] { 60.0, 60, 300, 360, 420 }, true)]
    [InlineData(new[] { 180.0, 180, 60, 60, 540 }, false)]
    [InlineData(new[] { 60.0, 180, 60, 180 }, true)]
    [InlineData(new[] { 150.0, 150, 330, 360 }, true)]
    [InlineData(new[] { 10.0, 10, 10, 3600 }, false)]
    [InlineData(new[] { 60.0, 120, 180, 60, 120, 180, 60 }, false)]
    [InlineData(new[] { 60.0, 60, 60, 132, 132, 180, 180 }, true)]
    [InlineData(new[] { 7200.0 }, false)]
    [InlineData(new[] { 60.0, 600 }, true)]
    [InlineData(new[] { 0.0, 0, 60, 600, 600 }, false)]
    [InlineData(new[] { 60.0, 60, 120, 120 }, false)]
    [InlineData(new[] { 60.0, 60, 121, 121 }, true)]
    [InlineData(new[] { 110.0, 110, 110, 180, 300, 400, 500 }, false)]
    public async Task Delta_gap_heuristic_flags_sparse_samples_exactly_when_the_median_exceeds_twice_the_mode(double[] gapSeconds, bool sparse)
    {
        var meter = Meter(MeasurementKind.DeltaUsage, "kWh");
        SeedGaps(meter, gapSeconds);

        var result = await Window(meter, Day, Day.AddDays(1));

        result.Flags.Should().Equal(sparse ? [UsageQualityFlag.SparseSamples] : [UsageQualityFlag.Ok]);
        result.RawValue.Should().Be(gapSeconds.Length + 1);
    }

    [Fact]
    public async Task Delta_sparse_samples_in_an_unknown_unit_keep_the_conversion_flag_first()
    {
        var meter = Meter(MeasurementKind.DeltaUsage, "flux");
        SeedGaps(meter, 60, 60, 300, 360, 420);

        var result = await Window(meter, Day, Day.AddDays(1));

        result.Flags.Should().Equal(UsageQualityFlag.UnsupportedConversion, UsageQualityFlag.SparseSamples);
    }

    [Fact]
    public async Task Power_gap_heuristic_alone_replaces_ok_by_sparse_samples_without_partial_estimate()
    {
        var meter = Meter(MeasurementKind.InstantaneousPower, "W");
        SeedGaps(meter, 60, 60, 300, 360, 420);

        var result = await Window(meter, Day, Day.AddDays(1));

        result.Flags.Should().Equal(UsageQualityFlag.SparseSamples);
    }

    [Fact]
    public async Task Power_samples_sharing_an_instant_are_paired_in_id_order()
    {
        var meter = Meter(MeasurementKind.InstantaneousPower, "W");
        Guid Id(int n) => new($"00000000-0000-0000-0000-{n:D12}");
        var (device, metric) = (meter.SourceDeviceId, meter.SourceProperty);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SET LOCAL enable_indexscan = off; SET LOCAL enable_indexonlyscan = off");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO telemetry.device_telemetry ("Id", logical_device_id, "RecordedAtUtc", "MetricName", "NumericValue", "Quality") VALUES
            ({Id(11)}, {device}, {Day.AddHours(3)}, {metric}, 0, 'normal'),
            ({Id(2)}, {device}, {Day.AddHours(1)}, {metric}, 100, 'normal'),
            ({Id(1)}, {device}, {Day.AddHours(1)}, {metric}, 10, 'normal'),
            ({Id(10)}, {device}, {Day}, {metric}, 0, 'normal')
            """);

        var result = await Window(meter, Day, Day.AddHours(4));

        result.RawValue.Should().BeApproximately(105, 1e-9);
    }

    [Fact]
    public async Task More_than_one_page_of_samples_is_summed_once_each_even_when_rows_share_an_instant()
    {
        var meter = Meter(MeasurementKind.DeltaUsage, "kWh");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO telemetry.device_telemetry ("Id", logical_device_id, "RecordedAtUtc", "MetricName", "NumericValue", "Quality")
            SELECT gen_random_uuid(), {meter.SourceDeviceId}::uuid,
                   {Day}::timestamptz + make_interval(secs => CASE WHEN abs(g - 10000) < 40 THEN 10000 ELSE g END),
                   {meter.SourceProperty}, 1, 'normal'
            FROM generate_series(0, 10000) g
            """);

        var result = await Window(meter, Day, Day.AddDays(1));

        result.RawValue.Should().Be(10_001);
    }

    [Fact]
    public async Task Hour_buckets_take_a_sample_on_their_edge_into_the_later_bucket_and_report_empty_buckets_as_zero()
    {
        var meter = await SaveMeter(MeasurementKind.DeltaUsage, "kWh");
        Seed(meter, (0, 1), (59, 2), (60, 4), (150, 8), (240, 16));

        var response = await Aggregate(meter, Day, Day.AddHours(4), UtilityGranularity.Hour);

        response.TimeSeries.Select(p => p.Usage).Should().Equal(3, 4, 8, 0);
        response.Rows.Single().Usage.Should().Be(15, "the sample at the window end is outside it");
    }

    [Fact]
    public async Task Power_pair_across_a_bucket_edge_is_split_between_the_buckets_by_time_and_the_buckets_add_up_to_the_total()
    {
        var meter = await SaveMeter(MeasurementKind.InstantaneousPower, "W");
        Seed(meter, (0, 1000), (30, 1000), (90, 1000), (120, 1000));

        var response = await Aggregate(meter, Day, Day.AddHours(3), UtilityGranularity.Hour);

        response.TimeSeries.Select(p => p.Usage).Should().SatisfyRespectively(
            first => first.Should().BeApproximately(1.0, 1e-9),
            second => second.Should().BeApproximately(1.0, 1e-9),
            third => third.Should().Be(0));
        response.Rows.Single().Usage.Should().BeApproximately(2.0, 1e-9);
    }

    [Fact]
    public async Task Month_buckets_split_at_utc_midnight_whatever_the_local_clock_change_around_it()
    {
        var meter = await SaveMeter(MeasurementKind.DeltaUsage, "kWh");
        var from = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        db.TelemetrySamples.AddRange(
            Raw(meter, new DateTimeOffset(2026, 3, 29, 1, 30, 0, TimeSpan.Zero), 1),
            Raw(meter, new DateTimeOffset(2026, 3, 31, 23, 59, 59, TimeSpan.Zero), 10),
            Raw(meter, new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero), 100));
        await db.SaveChangesAsync();

        var response = await Aggregate(meter, from, to, UtilityGranularity.Month);

        response.TimeSeries.Select(p => p.Usage).Should().Equal(11, 100);
        response.TimeSeries.Select(p => p.Bucket).Should().Equal(from, new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task Billing_period_buckets_split_at_the_plans_start_day_and_share_the_cost_by_usage()
    {
        var meter = await SaveMeter(MeasurementKind.DeltaUsage, "kWh");
        var plan = RatePlan(startDay: 15, rate: 2);
        db.TariffPlans.Add(plan);
        await db.SaveChangesAsync();
        var from = new DateTimeOffset(2026, 3, 10, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 4, 20, 0, 0, 0, TimeSpan.Zero);
        db.TelemetrySamples.AddRange(
            Raw(meter, from.AddDays(1), 3), Raw(meter, new DateTimeOffset(2026, 3, 15, 0, 0, 0, TimeSpan.Zero), 5), Raw(meter, new DateTimeOffset(2026, 4, 14, 23, 0, 0, TimeSpan.Zero), 7),
            Raw(meter, new DateTimeOffset(2026, 4, 15, 0, 0, 0, TimeSpan.Zero), 11));
        await db.SaveChangesAsync();

        var response = await Aggregate(meter, from, to, UtilityGranularity.BillingPeriod, plan.Id);

        response.TimeSeries.Select(p => p.Usage).Should().Equal(3, 12, 11);
        response.TimeSeries.Select(p => p.EstimatedCost).Should().Equal(6, 24, 22);
    }

    [Fact]
    public async Task Scheduled_coefficient_buckets_price_each_side_of_a_boundary_with_its_own_rate_for_a_delta_meter()
    {
        var meter = Meter(MeasurementKind.DeltaUsage, "kWh");
        db.TelemetrySamples.AddRange(
            Raw(meter, Day.AddHours(3), 1), Raw(meter, Day.AddHours(6), 10), Raw(meter, Day.AddHours(22).AddSeconds(-1), 100),
            Raw(meter, Day.AddHours(22), 1000), Raw(meter, Day.AddHours(23), 10000));
        await db.SaveChangesAsync();

        var result = await Tariff().EvaluateAsync(ScheduledPlan(meter), Day, Day.AddDays(1), [meter]);

        result.VariableCost.Should().Be(1 * 1 + (10 + 100) * 2 + (1000 + 10000) * 1);
    }

    [Fact]
    public async Task Scheduled_coefficient_buckets_split_a_power_pair_across_the_boundary_by_time_and_warn_about_a_sparse_bucket()
    {
        var meter = Meter(MeasurementKind.InstantaneousPower, "W");
        Seed(meter, (240, 1000), (300, 1000), (330, 1000), (390, 1000), (511, 1000));

        await db.SaveChangesAsync();
        var result = await Tariff().EvaluateAsync(ScheduledPlan(meter), Day, Day.AddDays(1), [meter]);

        result.VariableCost.Should().BeApproximately(2 * 1 + 2 * (0.5 + 121.0 / 60), 1e-9);
        result.QualityWarnings.Should().Contain(w => w.Contains("Meter 'Meter'", StringComparison.Ordinal) && w.Contains("infrequently", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Per_scheduled_usage_component_prices_each_rate_bucket_of_a_delta_meter()
    {
        var meter = Meter(MeasurementKind.DeltaUsage, "kWh");
        db.TelemetrySamples.AddRange(Raw(meter, Day.AddHours(5), 4), Raw(meter, Day.AddHours(6), 8), Raw(meter, Day.AddHours(22), 16));
        await db.SaveChangesAsync();

        var result = await Tariff().EvaluateAsync(SimpleScheduledPlan(meter), Day, Day.AddDays(1), [meter]);

        result.VariableCost.Should().Be(4 * 1 + 8 * 2 + 16 * 1);
    }

    [Fact]
    public async Task An_unmapped_per_scheduled_usage_component_prices_the_aggregated_meter()
    {
        var meter = await SaveMeter(MeasurementKind.DeltaUsage, "kWh");
        var plan = SimpleScheduledPlan(null);
        db.TariffPlans.Add(plan);
        db.TelemetrySamples.AddRange(Raw(meter, Day.AddHours(5), 4), Raw(meter, Day.AddHours(6), 8), Raw(meter, Day.AddHours(22), 16));
        await db.SaveChangesAsync();

        var response = await Aggregate(meter, Day, Day.AddDays(1), UtilityGranularity.Day, plan.Id);

        response.Rows.Single().EstimatedVariableCost.Should().Be(4 * 1 + 8 * 2 + 16 * 1);
    }

    [Fact]
    public async Task A_scheduled_plan_prices_every_hour_bucket_of_the_series_and_the_window_total()
    {
        var meter = await SaveMeter(MeasurementKind.DeltaUsage, "kWh");
        var plan = ScheduledPlan(meter);
        db.TariffPlans.Add(plan);
        db.TelemetrySamples.AddRange(Raw(meter, Day.AddHours(4).AddMinutes(30), 3), Raw(meter, Day.AddHours(5).AddMinutes(30), 5), Raw(meter, Day.AddHours(6), 7), Raw(meter, Day.AddHours(6).AddMinutes(40), 9));
        await db.SaveChangesAsync();

        var response = await Aggregate(meter, Day.AddHours(4), Day.AddHours(8), UtilityGranularity.Hour, plan.Id);

        response.TimeSeries.Select(p => p.Usage).Should().Equal(3, 5, 16, 0);
        response.TimeSeries.Select(p => p.EstimatedCost).Should().Equal(3, 5, 32, 0);
        response.Rows.Single().EstimatedVariableCost.Should().Be(3 + 5 + 32);
    }

    private async Task<UsageResult> Window(UtilityMeter meter, DateTimeOffset from, DateTimeOffset to)
    {
        await db.SaveChangesAsync();
        return await new ConsumptionCalculationService(db).CalculateAsync(meter, from, to, CancellationToken.None);
    }

    private TariffEvaluationService Tariff() =>
        new(new ConsumptionCalculationService(db), new FormulaEngine(), new ScheduledCoefficientResolver(), HomeConfigs.Default, TimeProvider.System, NullLogger<TariffEvaluationService>.Instance);

    private async Task<UtilityAggregationResponse> Aggregate(UtilityMeter meter, DateTimeOffset from, DateTimeOffset to, string granularity, Guid? planId = null)
    {
        await db.SaveChangesAsync();
        var consumption = new ConsumptionCalculationService(db);
        var service = new UtilityAggregationService(db, consumption, Tariff(), new CounterUseAgreementTests.PermissiveFilter(db), HomeConfigs.Default);
        return await service.GetAggregationAsync(Guid.NewGuid(),
            new UtilityAggregationRequest(["Electricity"], [meter.Id], null, null, planId, from, to, granularity, UtilityGroupBy.Meter, false));
    }

    private static UtilityMeter Meter(MeasurementKind kind, string unit) =>
        new(Guid.NewGuid(), "Meter", Domain.Entities.UtilityType.Electricity, Guid.NewGuid(), "m" + Guid.NewGuid().ToString("N"), unit, kind, null, null, true, null, Day);

    private async Task<UtilityMeter> SaveMeter(MeasurementKind kind, string unit)
    {
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "0x" + Guid.NewGuid().ToString("N")[..8], "Dev", "Outlet", null, DeviceAvailability.Online, Day);
        var meter = new UtilityMeter(Guid.NewGuid(), "Meter", Domain.Entities.UtilityType.Electricity, device.Id, "m" + Guid.NewGuid().ToString("N"), unit, kind, null, null, true, null, Day);
        db.UtilityMeters.Add(meter);
        await db.SaveChangesAsync();
        return meter;
    }

    private void Seed(UtilityMeter meter, params (int Minute, double Value)[] samples) =>
        db.TelemetrySamples.AddRange(samples.Select(s => Raw(meter, Day.AddMinutes(s.Minute), s.Value)));

    private void SeedGaps(UtilityMeter meter, params double[] gapSeconds)
    {
        var at = Day.AddMinutes(1);
        db.TelemetrySamples.Add(Raw(meter, at, 1));
        foreach (var gap in gapSeconds)
        {
            at = at.AddSeconds(gap);
            db.TelemetrySamples.Add(Raw(meter, at, 1));
        }
    }

    private static TelemetrySample Raw(UtilityMeter meter, DateTimeOffset at, double value) =>
        new(Guid.NewGuid(), meter.SourceDeviceId, at, meter.SourceProperty, value, null, null, null, "normal");

    private static TariffPlan RatePlan(int startDay, double rate)
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Rate", Domain.Entities.UtilityType.Electricity, "PLN", null, null, startDay, TariffMode.AdvancedFormula, Day);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0"));
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "usage", TariffVariableKind.MeasuredUsage, "kWh", null, null));
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "rate", TariffVariableKind.Constant, "PLN/kWh", rate, null));
        return plan;
    }

    private static TariffPlan ScheduledPlan(UtilityMeter meter)
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Scheduled", Domain.Entities.UtilityType.Electricity, "PLN", null, null, 1, TariffMode.AdvancedFormula, Day);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0"));
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "usage", TariffVariableKind.MeasuredUsage, "kWh", null, $"{{\"MeterId\": \"{meter.Id}\"}}"));
        plan.AddVariable(PeakRate(plan));
        return plan;
    }

    private static TariffPlan SimpleScheduledPlan(UtilityMeter? meter)
    {
        var plan = new TariffPlan(Guid.NewGuid(), "Simple", Domain.Entities.UtilityType.Electricity, "PLN", null, null, 1, TariffMode.SimpleComponents, Day);
        var mapping = meter is null ? null : $"{{\"MeterId\": \"{meter.Id}\"}}";
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "usage", TariffVariableKind.MeasuredUsage, "kWh", null, mapping));
        plan.AddVariable(PeakRate(plan));
        plan.AddComponent(new TariffComponent(Guid.NewGuid(), plan.Id, "Energy", TariffComponentType.PerScheduledUsage, "usage", "rate", null, null));
        return plan;
    }

    private static TariffVariable PeakRate(TariffPlan plan)
    {
        var rate = new TariffVariable(Guid.NewGuid(), plan.Id, "rate", TariffVariableKind.ScheduledCoefficient, "PLN/kWh", 1, null);
        rate.AddRule(new ScheduledCoefficientRule(Guid.NewGuid(), rate.Id, 1, 0, new TimeOnly(6, 0), new TimeOnly(22, 0), 2, null, null));
        rate.AddRule(new ScheduledCoefficientRule(Guid.NewGuid(), rate.Id, 1, 0, new TimeOnly(22, 0), new TimeOnly(6, 0), 1, null, null));
        return rate;
    }
}
