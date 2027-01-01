using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Utility;
using Reeve.Infrastructure.Utility;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed class CounterUseSeamTests
{
    private static readonly DateTimeOffset Day = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly FakeTimeProvider Clock = new(new DateTimeOffset(2026, 3, 3, 0, 0, 0, TimeSpan.Zero));

    private static async Task<(ReeveDbContext Db, AnalyticsService Analytics, Guid UserId, Guid DeviceId)> SeedAsync(string name)
    {
        var db = TestDbContextFactory.Create(name + Guid.NewGuid());
        var user = new User(Guid.NewGuid(), "u", "u", "u@example.com", UserStatus.Active, false);
        db.Users.Add(user);
        db.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, Day));
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, Guid.NewGuid(), "0xSEAM1", "Meter", "Outlet", null, DeviceAvailability.Online, Day);
        db.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), device.Id, "energy", "Energy", false, "Wh"));
        await db.SaveChangesAsync();

        var analytics = new AnalyticsService(db, TestAccessContexts.Create(db),
            new Reeve.Application.Analytics.AnalyticsSourceSelector(TimeSpan.FromDays(7)),
            new DeviceTelemetryHourlyQueries(db), TestAnalyticsMetrics.Create());
        return (db, analytics, user.Id, device.Id);
    }

    private static TelemetrySample Reading(Guid deviceId, double minute, double value, string metric = "energy") =>
        new(Guid.NewGuid(), deviceId, Day.AddMinutes(minute), metric, value, null, null, "watt_hour", "normal");

    [Fact]
    public async Task Use_over_rows_that_retention_dropped_comes_from_the_hourly_maximum_and_continues_into_the_raw_rows()
    {
        var (db, analytics, userId, deviceId) = await SeedAsync(nameof(Use_over_rows_that_retention_dropped_comes_from_the_hourly_maximum_and_continues_into_the_raw_rows));
        TelemetrySample[] old = [Reading(deviceId, 30, 1000), Reading(deviceId, 90, 1100), Reading(deviceId, 150, 1250), Reading(deviceId, 210, 1400)];
        db.TelemetrySamples.AddRange(old);
        db.TelemetrySamples.AddRange(Reading(deviceId, 270, 1450), Reading(deviceId, 330, 1500));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");
        db.TelemetrySamples.RemoveRange(old);
        await db.SaveChangesAsync();

        var from = Day.AddHours(1);
        var to = Day.AddHours(12);
        var series = new AnalyticsSeriesConfig(deviceId, "energy");
        var chart = await analytics.GetChartDataAsync(userId, new HistoricalChartRequest(from, to, [series]));
        var stats = await analytics.GetStatisticsAsync(userId, new StatisticsRequest(from, to, [series], ["use"]));

        const double Expected = 100 + 150 + 150 + 50 + 50;
        var use = chart.Series.Single().Use!;
        use.Sum(p => p.Value).Should().BeApproximately(Expected, 1e-9);
        use.Should().Contain(p => p.Bucket == Day.AddMinutes(255) && Math.Abs(p.Value - 50) < 1e-9);
        stats.Rows.Single().Use.Should().BeApproximately(Expected, 1e-9);
    }

    [Fact]
    public async Task Each_series_is_cut_off_at_its_own_first_raw_reading_when_two_are_read_together()
    {
        var (db, analytics, userId, deviceId) = await SeedAsync(nameof(Each_series_is_cut_off_at_its_own_first_raw_reading_when_two_are_read_together));
        db.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, "energy_b", "Energy B", false, "Wh"));
        double[] hourly = [1000, 1100, 1250, 1400, 1450, 1500];
        var old = hourly.SelectMany((v, i) => new[] { Reading(deviceId, 30 + 60 * i, v), Reading(deviceId, 30 + 60 * i, v, "energy_b") }).ToArray();
        db.TelemetrySamples.AddRange(old);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");
        db.TelemetrySamples.RemoveRange(old.Where(r => r.MetricName == "energy_b" || r.RecordedAtUtc < Day.AddMinutes(270)));
        db.TelemetrySamples.AddRange(Reading(deviceId, 510, 1600, "energy_b"), Reading(deviceId, 570, 1650, "energy_b"));
        await db.SaveChangesAsync();

        var from = Day.AddHours(1);
        var to = Day.AddHours(12);
        var request = new HistoricalChartRequest(from, to, [new AnalyticsSeriesConfig(deviceId, "energy"), new AnalyticsSeriesConfig(deviceId, "energy_b")]);
        var chart = await analytics.GetChartDataAsync(userId, request);

        double UseOf(string metric) => chart.Series.Single(s => s.MetricName == metric).Use!.Sum(p => p.Value);
        UseOf("energy").Should().BeApproximately(500, 1e-9);
        UseOf("energy_b").Should().BeApproximately(650, 1e-9);
    }

    [Fact]
    public async Task The_utility_total_and_buckets_read_the_same_seam_as_the_chart_over_rows_that_retention_dropped()
    {
        var (db, analytics, userId, deviceId) = await SeedAsync(nameof(The_utility_total_and_buckets_read_the_same_seam_as_the_chart_over_rows_that_retention_dropped));
        TelemetrySample[] old = [Reading(deviceId, 30, 1000), Reading(deviceId, 90, 1100), Reading(deviceId, 150, 1250), Reading(deviceId, 210, 1400)];
        db.TelemetrySamples.AddRange(old);
        db.TelemetrySamples.AddRange(Reading(deviceId, 270, 1450), Reading(deviceId, 330, 1500));
        var meter = new UtilityMeter(Guid.NewGuid(), "Meter", Domain.Entities.UtilityType.Electricity, deviceId, "energy", "watt_hour",
            Domain.Entities.MeasurementKind.CumulativeCounter, null, null, true, null, Day);
        db.UtilityMeters.Add(meter);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");
        db.TelemetrySamples.RemoveRange(old);
        await db.SaveChangesAsync();

        var from = Day.AddHours(1);
        var to = Day.AddHours(12);
        await StoredHours.FillAsync(db, Clock);
        var aggregation = new UtilityAggregationService(db, StoredHours.Reader(db, Clock), Substitute.For<ITariffEvaluationService>(), new CounterUseAgreementTests.PermissiveFilter(db), HomeConfigs.Default);

        var chart = await analytics.GetChartDataAsync(userId, new HistoricalChartRequest(from, to, [new AnalyticsSeriesConfig(deviceId, "energy")]));
        var utility = await aggregation.GetAggregationAsync(userId,
            new UtilityAggregationRequest(["Electricity"], null, null, null, null, from, to, UtilityGranularity.Hour, UtilityGroupBy.Meter, false));

        const double ExpectedWh = 100 + 150 + 150 + 50 + 50;
        chart.Series.Single().Use!.Sum(p => p.Value).Should().BeApproximately(ExpectedWh, 1e-9);
        utility.Rows.Single().Usage.Should().BeApproximately(ExpectedWh / 1000, 1e-9);
        utility.TimeSeries.Sum(p => p.Usage).Should().BeApproximately(ExpectedWh / 1000, 1e-9);
        utility.TimeSeries.Single(p => p.Bucket == Day.AddHours(1)).Usage.Should().BeApproximately(0.100, 1e-9);
        utility.TimeSeries.Single(p => p.Bucket == Day.AddHours(4)).Usage.Should().BeApproximately(0.050, 1e-9);
    }

    private static UtilityMeter AddMeter(ReeveDbContext db, Guid deviceId)
    {
        var meter = new UtilityMeter(Guid.NewGuid(), "Meter", Domain.Entities.UtilityType.Electricity, deviceId, "energy", "watt_hour",
            Domain.Entities.MeasurementKind.CumulativeCounter, null, null, true, null, Day);
        db.UtilityMeters.Add(meter);
        return meter;
    }

    [Fact]
    public async Task A_window_that_opens_within_an_hour_of_the_first_surviving_raw_row_still_starts_from_the_hourly_baseline()
    {
        var (db, analytics, userId, deviceId) = await SeedAsync(nameof(A_window_that_opens_within_an_hour_of_the_first_surviving_raw_row_still_starts_from_the_hourly_baseline));
        TelemetrySample[] old = [Reading(deviceId, 30, 1000), Reading(deviceId, 90, 1100)];
        db.TelemetrySamples.AddRange(old);
        db.TelemetrySamples.AddRange(Reading(deviceId, 150, 1160), Reading(deviceId, 210, 1200));
        var meter = AddMeter(db, deviceId);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");
        db.TelemetrySamples.RemoveRange(old);
        await db.SaveChangesAsync();

        var from = Day.AddHours(2);
        var to = Day.AddHours(12);
        var chart = await analytics.GetChartDataAsync(userId, new HistoricalChartRequest(from, to, [new AnalyticsSeriesConfig(deviceId, "energy")]));
        await StoredHours.FillAsync(db, Clock);
        var total = await StoredHours.UseAsync(db, Clock, meter, from, to);

        chart.Series.Single().Use!.Sum(p => p.Value).Should().BeApproximately(60 + 40, 1e-9);
        (total.NormalizedValue * 1000).Should().BeApproximately(60 + 40, 1e-9);
    }

    [Fact]
    public async Task A_time_of_use_tariff_that_spans_the_seam_prices_each_hour_in_its_own_period()
    {
        var (db, _, userId, deviceId) = await SeedAsync(nameof(A_time_of_use_tariff_that_spans_the_seam_prices_each_hour_in_its_own_period));
        TelemetrySample[] old = [Reading(deviceId, 30, 1000), Reading(deviceId, 90, 1100), Reading(deviceId, 150, 1250), Reading(deviceId, 210, 1400)];
        db.TelemetrySamples.AddRange(old);
        db.TelemetrySamples.AddRange(Reading(deviceId, 270, 1450), Reading(deviceId, 330, 1500));
        var meter = AddMeter(db, deviceId);

        var plan = new TariffPlan(Guid.NewGuid(), "ToU", Domain.Entities.UtilityType.Electricity, "PLN", null, null, 1, Domain.Entities.TariffMode.AdvancedFormula, Day);
        plan.SetFormula(new TariffFormula(Guid.NewGuid(), plan.Id, "usage * rate", "0"));
        plan.AddVariable(new TariffVariable(Guid.NewGuid(), plan.Id, "usage", TariffVariableKind.MeasuredUsage, null, null, $"{{\"MeterId\": \"{meter.Id}\"}}"));
        var rate = new TariffVariable(Guid.NewGuid(), plan.Id, "rate", TariffVariableKind.ScheduledCoefficient, null, 1.0, null);
        rate.AddRule(new ScheduledCoefficientRule(Guid.NewGuid(), rate.Id, 1, 0, new TimeOnly(3, 0), new TimeOnly(23, 0), 2.0, null, null));
        plan.AddVariable(rate);
        db.TariffPlans.Add(plan);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");
        db.TelemetrySamples.RemoveRange(old);
        await db.SaveChangesAsync();

        await StoredHours.FillAsync(db, Clock);
        var tariffs = new TariffEvaluationService(new FormulaEngine(), new ScheduledCoefficientResolver(), HomeConfigs.Default, Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TariffEvaluationService>.Instance);
        var aggregation = new UtilityAggregationService(db, StoredHours.Reader(db, Clock), tariffs, new CounterUseAgreementTests.PermissiveFilter(db), HomeConfigs.Default);

        var utility = await aggregation.GetAggregationAsync(userId, new UtilityAggregationRequest(
            ["Electricity"], null, null, null, plan.Id, Day.AddHours(1), Day.AddHours(12), UtilityGranularity.Hour, UtilityGroupBy.Meter, false));

        utility.Rows.Single().EstimatedVariableCost.Should().BeApproximately(0.100 + 0.150 + 2 * (0.150 + 0.050 + 0.050), 1e-9);
        utility.TimeSeries.Single(p => p.Bucket == Day.AddHours(2)).EstimatedCost.Should().BeApproximately(0.150, 1e-9);
        utility.TimeSeries.Single(p => p.Bucket == Day.AddHours(3)).EstimatedCost.Should().BeApproximately(0.300, 1e-9);
        utility.TimeSeries.Sum(p => p.EstimatedCost).Should().BeApproximately(utility.Rows.Single().EstimatedVariableCost, 1e-9);
    }

    [Fact]
    public async Task Windows_that_meet_on_an_hour_split_the_seam_without_counting_a_step_twice_or_dropping_one()
    {
        var (db, analytics, userId, deviceId) = await SeedAsync(nameof(Windows_that_meet_on_an_hour_split_the_seam_without_counting_a_step_twice_or_dropping_one));
        TelemetrySample[] old = [Reading(deviceId, 30, 1000), Reading(deviceId, 90, 1100), Reading(deviceId, 150, 1250), Reading(deviceId, 210, 1400)];
        db.TelemetrySamples.AddRange(old);
        db.TelemetrySamples.AddRange(Reading(deviceId, 270, 1450), Reading(deviceId, 330, 1500));
        var meter = AddMeter(db, deviceId);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");
        db.TelemetrySamples.RemoveRange(old);
        await db.SaveChangesAsync();

        await StoredHours.FillAsync(db, Clock);
        var series = new AnalyticsSeriesConfig(deviceId, "energy");
        async Task<double> Total(DateTimeOffset from, DateTimeOffset to) =>
            Math.Round((await StoredHours.UseAsync(db, Clock, meter, from, to)).NormalizedValue * 1000, 6);
        async Task<(double Chart, double Stats)> Surfaces(DateTimeOffset from, DateTimeOffset to) => (
            (await analytics.GetChartDataAsync(userId, new HistoricalChartRequest(from, to, [series]))).Series.Single().Use!.Sum(p => p.Value),
            (await analytics.GetStatisticsAsync(userId, new StatisticsRequest(from, to, [series], ["use"]))).Rows.Single().Use!.Value);

        (await Total(Day.AddHours(1), Day.AddHours(3))).Should().Be(250);
        (await Total(Day.AddHours(3), Day.AddHours(12))).Should().Be(250);
        (await Total(Day.AddHours(1), Day.AddHours(12))).Should().Be(500);
        (await Surfaces(Day.AddHours(3), Day.AddHours(12))).Should().Be((250, 250));
        (await Surfaces(Day.AddHours(1), Day.AddHours(12))).Should().Be((500, 500));
    }

    private static async Task<(ReeveDbContext Db, AnalyticsService Analytics, Guid UserId, Guid DeviceId, UtilityMeter Meter)> SeedDroppedHoursAsync(string name, double dropBeforeMinute)
    {
        var (db, analytics, userId, deviceId) = await SeedAsync(name);
        TelemetrySample[] old = [Reading(deviceId, 30, 1000), Reading(deviceId, 90, 1100), Reading(deviceId, 150, 1250), Reading(deviceId, 210, 1400)];
        db.TelemetrySamples.AddRange(old);
        db.TelemetrySamples.AddRange(Reading(deviceId, 270, 1450), Reading(deviceId, 330, 1500));
        var meter = AddMeter(db, deviceId);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);");
        db.TelemetrySamples.RemoveRange(old.Where(r => r.RecordedAtUtc < Day.AddMinutes(dropBeforeMinute)));
        await db.SaveChangesAsync();
        return (db, analytics, userId, deviceId, meter);
    }

    [Fact]
    public async Task Windows_that_meet_in_the_middle_of_an_hour_past_retention_add_up_to_the_whole()
    {
        var (db, _, _, _, meter) = await SeedDroppedHoursAsync(nameof(Windows_that_meet_in_the_middle_of_an_hour_past_retention_add_up_to_the_whole), 240);
        await StoredHours.FillAsync(db, Clock);
        async Task<double> Total(DateTimeOffset from, DateTimeOffset to) =>
            Math.Round((await StoredHours.UseAsync(db, Clock, meter, from, to)).NormalizedValue * 1000, 6);

        var first = await Total(Day.AddHours(1), Day.AddMinutes(150));
        var second = await Total(Day.AddMinutes(150), Day.AddHours(12));
        var whole = await Total(Day.AddHours(1), Day.AddHours(12));

        first.Should().Be(175, "the stored hour the windows meet in is split by time");
        second.Should().Be(325);
        (first + second).Should().Be(whole);
    }

    [Fact]
    public async Task A_window_that_starts_in_the_first_raw_hour_counts_the_raw_steps_from_the_hourly_baseline_before_it()
    {
        var (db, analytics, userId, deviceId, meter) = await SeedDroppedHoursAsync(nameof(A_window_that_starts_in_the_first_raw_hour_counts_the_raw_steps_from_the_hourly_baseline_before_it), 240);
        var from = Day.AddMinutes(250);
        var to = Day.AddHours(12);
        var series = new AnalyticsSeriesConfig(deviceId, "energy");

        await StoredHours.FillAsync(db, Clock);
        var total = await StoredHours.UseAsync(db, Clock, meter, from, to);
        var chart = await analytics.GetChartDataAsync(userId, new HistoricalChartRequest(from, to, [series]));
        var stats = await analytics.GetStatisticsAsync(userId, new StatisticsRequest(from, to, [series], ["use"]));

        (total.NormalizedValue * 1000).Should().BeApproximately(50 * (50.0 / 60) + 50, 1e-9, "the stored first hour is split by time");
        chart.Series.Single().Use!.Sum(p => p.Value).Should().BeApproximately(100, 1e-9);
        stats.Rows.Single().Use.Should().BeApproximately(100, 1e-9);
    }
}
