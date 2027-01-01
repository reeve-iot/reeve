using AwesomeAssertions;
using Reeve.Infrastructure.Utility.Hours;
using Microsoft.Extensions.Time.Testing;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed class CounterUseAgreementTests
{
    private static readonly DateTimeOffset From = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = From.AddHours(12);

    private static readonly (double Minute, double Value)[] Readings =
    [
        (-30, 600), (40, 610), (61, 612), (62, 5), (70, 12), (185, 40), (300, 100), (360, 95), (720, 500),
    ];

    internal sealed class PermissiveFilter(ReeveDbContext db) : UtilityDeviceAccessFilter(TestAccessContexts.Create(db))
    {
        public override Task<HashSet<Guid>> FilterAccessibleDeviceIdsAsync(Guid userId, IEnumerable<Guid> deviceIds, CancellationToken ct)
            => Task.FromResult(new HashSet<Guid>(deviceIds));
    }

    private sealed record Fixture(
        AnalyticsService Analytics,
        UtilityAggregationService Aggregation,
        MeterUseReader Reader,
        TimeProvider Clock,
        UtilityMeter Meter,
        Guid UserId,
        Guid DeviceId,
        ReeveDbContext Db);

    private static async Task<Fixture> SeedAsync(
        IEnumerable<(double Minute, double Value, string Unit)>? readings = null, DateTimeOffset? now = null)
    {
        var db = TestDbContextFactory.Create(nameof(CounterUseAgreementTests) + Guid.NewGuid());
        var user = new User(Guid.NewGuid(), "u", "u", "u@example.com", UserStatus.Active, false);
        db.Users.Add(user);
        db.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, From));
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "0xCOUNTER1", "TV", "Outlet", null, DeviceAvailability.Online, From);
        db.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), device.Id, "energy", "Energy", false, "Wh"));
        foreach (var (minute, value, unit) in readings ?? Readings.Select(r => (r.Minute, r.Value, "watt_hour")))
            db.TelemetrySamples.Add(new TelemetrySample(Guid.NewGuid(), device.Id, From.AddMinutes(minute), "energy", value, null, null, unit, "normal"));
        var meter = new UtilityMeter(Guid.NewGuid(), "TV", Domain.Entities.UtilityType.Electricity, device.Id, "energy", "watt_hour",
            Domain.Entities.MeasurementKind.CumulativeCounter, null, null, true, null, From);
        db.UtilityMeters.Add(meter);
        var clock = new FakeTimeProvider(now ?? From.AddDays(2));
        await StoredHours.FillAsync(db, clock);

        var analytics = new AnalyticsService(db, TestAccessContexts.Create(db),
            new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7)),
            new DeviceTelemetryHourlyQueries(db), TestAnalyticsMetrics.Create());
        var reader = StoredHours.Reader(db, clock);
        var aggregation = new UtilityAggregationService(db, reader, Substitute.For<ITariffEvaluationService>(), new PermissiveFilter(db), HomeConfigs.Default);
        return new Fixture(analytics, aggregation, reader, clock, meter, user.Id, device.Id, db);
    }

    [Fact]
    public async Task The_chart_buckets_the_statistics_row_the_total_and_the_utility_buckets_all_report_the_same_use()
    {
        var f = await SeedAsync();
        const double ExpectedWh = 10 + 2 + 5 + 7 + 28 + 60 + 405;

        var chart = await f.Analytics.GetChartDataAsync(f.UserId,
            new HistoricalChartRequest(From, To, [new AnalyticsSeriesConfig(f.DeviceId, "energy")]));
        var use = chart.Series.Single().Use!;

        var stats = await f.Analytics.GetStatisticsAsync(f.UserId,
            new StatisticsRequest(From, To, [new AnalyticsSeriesConfig(f.DeviceId, "energy")], ["use"]));

        var total = await StoredHours.UseAsync(f.Db, f.Clock, f.Meter, From, To);

        var aggregation = await f.Aggregation.GetAggregationAsync(f.UserId,
            new UtilityAggregationRequest(["Electricity"], null, null, null, null, From, To, UtilityGranularity.Hour, UtilityGroupBy.Meter, false));

        use.Should().Contain(p => p.Bucket == From.AddHours(1) && Math.Abs(p.Value - 14) < 1e-9);
        use.Should().Contain(p => p.Bucket == To.AddMinutes(-15) && Math.Abs(p.Value - 405) < 1e-9);
        use.Sum(p => p.Value).Should().BeApproximately(ExpectedWh, 1e-9);
        stats.Rows.Single().Use.Should().BeApproximately(ExpectedWh, 1e-9);
        (total.NormalizedValue * 1000).Should().BeApproximately(ExpectedWh, 1e-9);
        aggregation.Rows.Single().Usage.Should().BeApproximately(ExpectedWh / 1000, 1e-9);
        aggregation.TimeSeries.Sum(p => p.Usage).Should().BeApproximately(ExpectedWh / 1000, 1e-9);
    }

    [Fact]
    public async Task A_window_read_through_the_hourly_aggregate_reports_the_use_the_raw_rows_give()
    {
        var readings = Enumerable.Range(0, 10 * 24 * 4)
            .Select(i => ((double)(i * 15 + 10), 1000.0 + i * 3, "watt_hour"))
            .Append((10.0 * 24 * 60 + 20, 9000.0, "watt_hour"));
        var f = await SeedAsync(readings, From.AddDays(10).AddMinutes(45));
        await f.Db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");
        var wideFrom = From.AddMinutes(20);
        var wideTo = From.AddDays(10).AddMinutes(30);

        var total = await StoredHours.UseAsync(f.Db, f.Clock, f.Meter, wideFrom, wideTo);
        var stats = await f.Analytics.GetStatisticsAsync(f.UserId,
            new StatisticsRequest(wideFrom, wideTo, [new AnalyticsSeriesConfig(f.DeviceId, "energy")], ["use"]));
        var chart = await f.Analytics.GetChartDataAsync(f.UserId,
            new HistoricalChartRequest(wideFrom, wideTo, [new AnalyticsSeriesConfig(f.DeviceId, "energy")]));

        const double ExpectedWh = 9000 - 1000;
        (total.NormalizedValue * 1000).Should().BeApproximately(ExpectedWh - 9 + 6, 1e-6, "the stored first hour is split by time");
        stats.Rows.Single().Use.Should().BeApproximately(ExpectedWh, 1e-6);
        chart.Series.Single().Use!.Sum(p => p.Value).Should().BeApproximately(ExpectedWh, 1e-6);
    }

    [Fact]
    public async Task A_step_that_crosses_a_bucket_edge_lands_on_the_bucket_of_the_reading_that_ends_it()
    {
        var f = await SeedAsync();

        var aggregation = await f.Aggregation.GetAggregationAsync(f.UserId,
            new UtilityAggregationRequest(["Electricity"], null, null, null, null, From, To, UtilityGranularity.Hour, UtilityGroupBy.Meter, false));

        aggregation.TimeSeries.Single(p => p.Bucket == From.AddHours(3)).Usage.Should().BeApproximately(0.028, 1e-9);
        aggregation.TimeSeries.Single(p => p.Bucket == From.AddHours(11)).Usage.Should().BeApproximately(0.405, 1e-9);
        aggregation.TimeSeries.Single(p => p.Bucket == From.AddHours(2)).Usage.Should().Be(0);
        aggregation.TimeSeries.Single(p => p.Bucket == From.AddHours(0)).Usage.Should().BeApproximately(0.010, 1e-9);
        aggregation.TimeSeries.Single(p => p.Bucket == From.AddHours(4)).Usage.Should().BeApproximately(0.060, 1e-9);
        aggregation.TimeSeries.Single(p => p.Bucket == From.AddHours(5)).Usage.Should().Be(0);
    }

    [Fact]
    public async Task A_reading_stamped_at_the_period_end_closes_the_period_and_is_priced_in_it()
    {
        var f = await SeedAsync([(0, 100_000, "watt_hour"), (60, 110_000, "watt_hour")]);
        var plan = new TariffPlan(Guid.NewGuid(), "Flat", Domain.Entities.UtilityType.Electricity, "USD", null, null, 1, Domain.Entities.TariffMode.SimpleComponents, From);
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "EnergyUsage", TariffVariableKind.MeasuredUsage, "kWh", null, $"{{\"MeterId\": \"{f.Meter.Id}\"}}"));
        plan.AddComponent(new TariffComponent(Guid.NewGuid(), plan.Id, "Consumption Charge", TariffComponentType.PerUsage, "EnergyUsage", null, 0.15, "USD/kWh"));
        f.Db.TariffPlans.Add(plan);
        await f.Db.SaveChangesAsync();
        var tariffs = new TariffEvaluationService(new FormulaEngine(), new ScheduledCoefficientResolver(), HomeConfigs.Default, TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TariffEvaluationService>.Instance);
        var aggregation = new UtilityAggregationService(f.Db, f.Reader, tariffs, new PermissiveFilter(f.Db), HomeConfigs.Default);

        async Task<UtilityAggregationRow> Row(DateTimeOffset from, DateTimeOffset to) => (await aggregation.GetAggregationAsync(f.UserId,
            new UtilityAggregationRequest(["Electricity"], [f.Meter.Id], null, null, plan.Id, from, to, "None", UtilityGroupBy.Meter, false))).Rows.Single();

        var window = await Row(From, From.AddHours(1));
        var nextWindow = await Row(From.AddHours(1), From.AddHours(2));

        window.Usage.Should().BeApproximately(10, 1e-9);
        window.EstimatedTotalCost.Should().BeApproximately(1.5, 1e-9);
        nextWindow.Usage.Should().Be(0);
    }

    [Fact]
    public async Task Adjacent_windows_state_the_use_once_whichever_read_asks()
    {
        var f = await SeedAsync();
        DateTimeOffset[] edges = [From, From.AddHours(5), From.AddHours(6), To];

        async Task<double[]> Wh(Func<DateTimeOffset, DateTimeOffset, Task<double>> read) =>
            [await read(edges[0], edges[1]), await read(edges[1], edges[2]), await read(edges[2], edges[3]), await read(edges[0], edges[3])];

        var consumption = await Wh(async (a, b) => (await StoredHours.UseAsync(f.Db, f.Clock, f.Meter, a, b)).NormalizedValue * 1000);
        var statistics = await Wh(async (a, b) => (await f.Analytics.GetStatisticsAsync(f.UserId,
            new StatisticsRequest(a, b, [new AnalyticsSeriesConfig(f.DeviceId, "energy")], ["use"]))).Rows.Single().Use ?? 0);
        var buckets = await Wh(async (a, b) => (await f.Aggregation.GetAggregationAsync(f.UserId,
            new UtilityAggregationRequest(["Electricity"], null, null, null, null, a, b, UtilityGranularity.Hour, UtilityGroupBy.Meter, false))).TimeSeries.Sum(p => p.Usage) * 1000);

        foreach (var wh in new[] { consumption, statistics, buckets })
        {
            wh[0].Should().BeApproximately(10 + 2 + 5 + 7 + 28 + 60, 1e-6);
            wh[1].Should().BeApproximately(0, 1e-6);
            wh[2].Should().BeApproximately(405, 1e-6);
            (wh[0] + wh[1] + wh[2]).Should().BeApproximately(wh[3], 1e-6);
        }
    }

    [Fact]
    public async Task A_series_stored_in_kWh_is_a_counter_too_and_a_mixed_one_is_converted_reading_by_reading()
    {
        var f = await SeedAsync([(-30, 1.0, "kWh"), (10, 1.2, "kWh"), (20, 1500, "watt_hour")]);

        var chart = await f.Analytics.GetChartDataAsync(f.UserId,
            new HistoricalChartRequest(From, To, [new AnalyticsSeriesConfig(f.DeviceId, "energy")]));
        var stats = await f.Analytics.GetStatisticsAsync(f.UserId,
            new StatisticsRequest(From, To, [new AnalyticsSeriesConfig(f.DeviceId, "energy")], ["use"]));

        chart.Series.Single().Use!.Sum(p => p.Value).Should().BeApproximately(500, 1e-6);
        chart.Series.Single().HeldUntilUtc.Should().BeNull();
        stats.Rows.Single().Use.Should().BeApproximately(500, 1e-6);
    }

    [Fact]
    public async Task A_series_listed_twice_in_one_request_is_answered_and_a_lone_reading_states_no_use()
    {
        var f = await SeedAsync([(10, 100, "watt_hour")]);
        var series = new AnalyticsSeriesConfig(f.DeviceId, "energy");

        var chart = await f.Analytics.GetChartDataAsync(f.UserId, new HistoricalChartRequest(From, To, [series, series]));
        var stats = await f.Analytics.GetStatisticsAsync(f.UserId, new StatisticsRequest(From, To, [series], ["use"]));

        chart.Series.Should().HaveCount(2).And.OnlyContain(s => s.Use != null && s.Use.Count == 0);
        stats.Rows.Single().Use.Should().BeNull();
    }

    [Fact]
    public async Task A_reading_on_a_tariff_band_boundary_is_priced_in_the_band_it_closes()
    {
        var f = await SeedAsync([(-30, 1000, "watt_hour"), (120, 1100, "watt_hour"), (180, 1250, "watt_hour"), (240, 1400, "watt_hour")]);

        var plan = new TariffPlan(Guid.NewGuid(), "ToU", Domain.Entities.UtilityType.Electricity, "PLN", null, null, 1, Domain.Entities.TariffMode.AdvancedFormula, From);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0"));
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "usage", TariffVariableKind.MeasuredUsage, null, null, $"{{\"MeterId\": \"{f.Meter.Id}\"}}"));
        var rate = new TariffVariable(Guid.NewGuid(), plan.Id, "rate", TariffVariableKind.ScheduledCoefficient, null, 1.0, null);
        rate.AddRule(new ScheduledCoefficientRule(Guid.NewGuid(), rate.Id, 1, 0, new TimeOnly(3, 0), new TimeOnly(23, 0), 2.0, null, null));
        plan.AddVariable(rate);
        f.Db.TariffPlans.Add(plan);
        await f.Db.SaveChangesAsync();
        var tariffs = new TariffEvaluationService(new FormulaEngine(), new ScheduledCoefficientResolver(), HomeConfigs.Default, TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TariffEvaluationService>.Instance);
        var aggregation = new UtilityAggregationService(f.Db, f.Reader, tariffs, new PermissiveFilter(f.Db), HomeConfigs.Default);

        var utility = await aggregation.GetAggregationAsync(f.UserId, new UtilityAggregationRequest(
            ["Electricity"], null, null, null, plan.Id, From.AddHours(1), From.AddHours(12), UtilityGranularity.Hour, UtilityGroupBy.Meter, false));

        utility.Rows.Single().Usage.Should().BeApproximately(0.400, 1e-9);
        utility.Rows.Single().EstimatedVariableCost.Should().BeApproximately(0.250 + 2 * 0.150, 1e-9);
        utility.TimeSeries.Sum(p => p.EstimatedCost).Should().BeApproximately(utility.Rows.Single().EstimatedVariableCost, 1e-9);
    }
}
