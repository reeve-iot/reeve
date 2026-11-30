using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Application.Analytics;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Analytics;

[Collection("InfrastructureIntegration")]
public sealed class HourlyAggregateReadsTests
{
    private static readonly DateTimeOffset Start = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Power = "outlet.power.power";
    private const string Energy = "outlet.power.energy";
    private const string Voltage = "outlet.power.voltage";

    [Fact]
    public async Task Statistics_weigh_the_average_by_the_samples_not_by_the_hourly_averages()
    {
        await using var f = await CreateAsync(nameof(Statistics_weigh_the_average_by_the_samples_not_by_the_hourly_averages));
        await SeedAsync(f,
            Sample(f.Device, Power, Start.AddMinutes(5), 10.0, "watt"),
            Sample(f.Device, Power, Start.AddMinutes(25), 20.0, "watt"),
            Sample(f.Device, Power, Start.AddHours(1).AddMinutes(5), 30.0, "watt"));

        var result = await f.Service.GetStatisticsAsync(f.User.Id, Request(f, Power));

        var row = result.Rows.Should().ContainSingle().Subject;
        row.Count.Should().Be(3);
        row.Sum.Should().Be(60.0);
        row.Min.Should().Be(10.0);
        row.Max.Should().Be(30.0);
        row.Avg.Should().Be(20.0, "the hourly averages are 15 and 30, but the average of the samples is 20");
        row.Range.Should().Be(20.0);
        row.Unit.Should().Be("watt");
        row.Stddev.Should().BeNull();
        row.Median.Should().BeNull();
        row.P95.Should().BeNull();
        row.First.Should().BeNull();
        row.Last.Should().BeNull();
    }

    [Fact]
    public async Task Statistics_of_a_series_with_one_hourly_row_are_that_rows_values()
    {
        await using var f = await CreateAsync(nameof(Statistics_of_a_series_with_one_hourly_row_are_that_rows_values));
        await SeedAsync(f, Sample(f.Device, Power, Start.AddMinutes(30), 7.5, "watt"));

        var result = await f.Service.GetStatisticsAsync(f.User.Id, Request(f, Power));

        var row = result.Rows.Should().ContainSingle().Subject;
        (row.Count, row.Sum, row.Min, row.Max, row.Avg, row.Unit).Should().Be((1L, 7.5, 7.5, 7.5, 7.5, "watt"));
    }

    [Fact]
    public async Task Statistics_leave_out_a_series_without_hourly_rows_and_an_empty_request_reads_nothing()
    {
        await using var f = await CreateAsync(nameof(Statistics_leave_out_a_series_without_hourly_rows_and_an_empty_request_reads_nothing));
        await SeedAsync(f, Sample(f.Device, Power, Start.AddMinutes(30), 4.0, "watt"));

        var result = await f.Service.GetStatisticsAsync(f.User.Id, Request(f, Power, "nothing.stored"));
        result.Rows.Should().ContainSingle().Which.MetricName.Should().Be(Power);

        (await f.Hourly.GetHourlyTotalsAsync([], Start, Start.AddDays(30))).Should().BeEmpty();
        (await f.Hourly.GetHourlyAveragesAsync([], Start, Start.AddDays(30))).Should().BeEmpty();
    }

    [Fact]
    public async Task Statistics_name_the_unit_of_the_hours_that_carry_one()
    {
        await using var f = await CreateAsync(nameof(Statistics_name_the_unit_of_the_hours_that_carry_one));
        await SeedAsync(f,
            Sample(f.Device, Energy, Start.AddMinutes(5), 1000.0, null),
            Sample(f.Device, Energy, Start.AddHours(1).AddMinutes(5), 1100.0, "watt_hour"),
            Sample(f.Device, Energy, Start.AddHours(1).AddMinutes(6), 1200.0, null),
            Sample(f.Device, Energy, Start.AddHours(2).AddMinutes(5), 1300.0, null),
            Sample(f.Device, Power, Start.AddMinutes(5), 1.0, null),
            Sample(f.Device, Power, Start.AddHours(1).AddMinutes(5), 2.0, null));

        var result = await f.Service.GetStatisticsAsync(f.User.Id, Request(f, Energy, Power));

        result.Rows.Should().ContainSingle(r => r.MetricName == Energy).Which.Unit.Should().Be("watt_hour",
            "an hour without a unit does not hide the unit of the others");
        result.Rows.Should().ContainSingle(r => r.MetricName == Power).Which.Unit.Should().BeNull();
        result.Rows.Single(r => r.MetricName == Energy).Count.Should().Be(4);
    }

    [Fact]
    public async Task Statistics_keep_each_requested_series_apart_and_ignore_the_others()
    {
        await using var f = await CreateAsync(nameof(Statistics_keep_each_requested_series_apart_and_ignore_the_others));
        var other = LogicalDeviceTestBuilder.AddLogicalDevice(
            f.Db, Guid.NewGuid(), "0xHRLY02", "Second", "Outlet", null, DeviceAvailability.Online, Start);
        await f.Db.SaveChangesAsync();
        await SeedAsync(f,
            Sample(f.Device, Power, Start.AddMinutes(5), 10.0, "watt"),
            Sample(f.Device, Power, Start.AddMinutes(6), 30.0, "watt"),
            Sample(f.Device, Energy, Start.AddMinutes(5), 500.0, "watt_hour"),
            Sample(f.Device, "unrequested", Start.AddMinutes(5), 99.0, "watt"),
            Sample(other, Power, Start.AddMinutes(5), 1.0, "watt"));

        var request = new StatisticsRequest(Start, Start.AddDays(30),
            [new AnalyticsSeriesConfig(f.Device.Id, Power), new AnalyticsSeriesConfig(f.Device.Id, Energy), new AnalyticsSeriesConfig(other.Id, Power)],
            ["min", "max", "avg"]);
        var result = await f.Service.GetStatisticsAsync(f.User.Id, request);

        result.Rows.Should().HaveCount(3);
        var first = result.Rows.Single(r => r.LogicalDeviceId == f.Device.Id && r.MetricName == Power);
        (first.Count, first.Sum, first.Min, first.Max, first.Avg).Should().Be((2L, 40.0, 10.0, 30.0, 20.0));
        var energy = result.Rows.Single(r => r.MetricName == Energy);
        (energy.Count, energy.Sum, energy.Avg).Should().Be((1L, 500.0, 500.0));
        var second = result.Rows.Single(r => r.LogicalDeviceId == other.Id);
        (second.Count, second.Sum).Should().Be((1L, 1.0));
    }

    [Fact]
    public async Task Statistics_start_at_the_hour_the_window_starts_in()
    {
        await using var f = await CreateAsync(nameof(Statistics_start_at_the_hour_the_window_starts_in));
        var from = Start.AddHours(1);
        var to = Start.AddDays(10);
        await SeedAsync(f,
            Sample(f.Device, Power, Start.AddMinutes(30), 1000.0, "watt"),
            Sample(f.Device, Power, from.AddMinutes(30), 1.0, "watt"),
            Sample(f.Device, Power, to.AddMinutes(-30), 2.0, "watt"),
            Sample(f.Device, Power, to.AddMinutes(90), 2000.0, "watt"));

        var totals = await f.Hourly.GetHourlyTotalsAsync([(f.Device.Id, Power)], from, to);

        var total = totals.Should().ContainSingle().Subject;
        (total.Count, total.Sum).Should().Be((2L, 3.0), "the hour before the window and the hour after its end are out");
    }

    [Fact]
    public async Task The_one_hour_chart_draws_the_hourly_averages_of_each_series_in_order()
    {
        await using var f = await CreateAsync(nameof(The_one_hour_chart_draws_the_hourly_averages_of_each_series_in_order), threshold: TimeSpan.FromDays(1));
        await SeedAsync(f,
            Sample(f.Device, Power, Start.AddMinutes(5), 10.0, null),
            Sample(f.Device, Power, Start.AddMinutes(25), 20.0, null),
            Sample(f.Device, Power, Start.AddHours(1).AddMinutes(5), 40.0, "watt"),
            Sample(f.Device, Power, Start.AddHours(3).AddMinutes(5), 50.0, "watt"),
            Sample(f.Device, Voltage, Start.AddHours(2).AddMinutes(5), 700.0, "volt"));

        var chart = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(Start, Start.AddDays(3),
            [new AnalyticsSeriesConfig(f.Device.Id, Power), new AnalyticsSeriesConfig(f.Device.Id, Voltage)]));

        chart.BucketInterval.Should().Be("1 hour");
        var power = chart.Series.Single(s => s.MetricName == Power);
        power.Unit.Should().Be("watt", "the first hour carries no unit, the series takes the first one that has it");
        power.Points.Select(p => (p.Bucket, p.Value)).Should().Equal(
            (Start, 15.0), (Start.AddHours(1), 40.0), (Start.AddHours(3), 50.0));
        var voltage = chart.Series.Single(s => s.MetricName == Voltage);
        voltage.Points.Select(p => (p.Bucket, p.Value)).Should().Equal((Start.AddHours(2), 700.0));
    }

    [Fact]
    public async Task The_six_hour_chart_follows_the_UTC_grid_whatever_the_window_start_and_weighs_by_samples()
    {
        await using var f = await CreateAsync(nameof(The_six_hour_chart_follows_the_UTC_grid_whatever_the_window_start_and_weighs_by_samples));
        var from = Start.AddHours(3);
        await SeedAsync(f,
            Sample(f.Device, Power, from.AddMinutes(5), 10.0, null),
            Sample(f.Device, Power, from.AddMinutes(25), 20.0, null),
            Sample(f.Device, Power, Start.AddHours(5).AddMinutes(59), 30.0, "watt"),
            Sample(f.Device, Power, Start.AddHours(6), 100.0, "watt"),
            Sample(f.Device, Power, Start.AddHours(23).AddMinutes(30), 50.0, "watt"),
            Sample(f.Device, Voltage, Start.AddHours(7), 230.0, "volt"));

        var chart = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(from, from.AddDays(10),
            [new AnalyticsSeriesConfig(f.Device.Id, Power), new AnalyticsSeriesConfig(f.Device.Id, Voltage)]));

        chart.BucketInterval.Should().Be("6 hours");
        var power = chart.Series.Single(s => s.MetricName == Power);
        power.Unit.Should().Be("watt");
        power.Points.Select(p => (p.Bucket, p.Value)).Should().Equal(
            (Start, 20.0), (Start.AddHours(6), 100.0), (Start.AddHours(18), 50.0));
        chart.Series.Single(s => s.MetricName == Voltage).Points.Select(p => (p.Bucket, p.Value)).Should().Equal(
            (Start.AddHours(6), 230.0));
    }

    [Fact]
    public async Task The_one_day_chart_splits_at_UTC_midnight_whatever_the_window_start()
    {
        await using var f = await CreateAsync(nameof(The_one_day_chart_splits_at_UTC_midnight_whatever_the_window_start));
        var from = Start.AddHours(20);
        await SeedAsync(f,
            Sample(f.Device, Power, from.AddMinutes(10), 8.0, "watt"),
            Sample(f.Device, Power, Start.AddHours(23).AddMinutes(30), 10.0, "watt"),
            Sample(f.Device, Power, Start.AddHours(24).AddMinutes(30), 40.0, "watt"),
            Sample(f.Device, Power, Start.AddDays(2).AddHours(12), 4.0, "watt"));

        var chart = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(from, from.AddDays(40),
            [new AnalyticsSeriesConfig(f.Device.Id, Power)]));

        chart.BucketInterval.Should().Be("1 day");
        chart.Series.Single().Points.Select(p => (p.Bucket, p.Value)).Should().Equal(
            (Start, 9.0), (Start.AddDays(1), 40.0), (Start.AddDays(2), 4.0));
    }

    [Fact]
    public async Task The_raw_chart_averages_each_bucket_over_a_half_open_window_and_skips_readings_without_a_number()
    {
        await using var f = await CreateAsync(nameof(The_raw_chart_averages_each_bucket_over_a_half_open_window_and_skips_readings_without_a_number));
        var from = Start.AddHours(10);
        var to = from.AddHours(24);
        await SeedAsync(f,
            Sample(f.Device, Power, from.AddMinutes(-1), 999.0, "watt"),
            Sample(f.Device, Power, from, 10.0, "watt"),
            Sample(f.Device, Power, from.AddMinutes(14).AddSeconds(59), 20.0, "watt"),
            Sample(f.Device, Power, from.AddMinutes(15), 40.0, "watt"),
            new TelemetrySample(Guid.NewGuid(), f.Device.Id, from.AddMinutes(31), Power, null, "unavailable", null, "watt", "normal"),
            Sample(f.Device, Power, to, 888.0, "watt"));

        var chart = await f.Service.GetChartDataAsync(f.User.Id, new HistoricalChartRequest(from, to, [new AnalyticsSeriesConfig(f.Device.Id, Power)]));

        chart.BucketInterval.Should().Be("15 minutes");
        var power = chart.Series.Single();
        power.Unit.Should().Be("watt");
        power.Points.Select(p => (p.Bucket, p.Value)).Should().Equal(
            (from, 15.0), (from.AddMinutes(15), 40.0));
    }

    [Fact]
    public async Task Statistics_over_a_short_window_are_computed_from_the_samples_and_a_single_sample_has_no_spread()
    {
        await using var f = await CreateAsync(nameof(Statistics_over_a_short_window_are_computed_from_the_samples_and_a_single_sample_has_no_spread));
        await SeedAsync(f,
            Sample(f.Device, Voltage, Start.AddMinutes(5), 230.0, "volt"),
            Sample(f.Device, Power, Start.AddMinutes(5), 10.0, "watt"),
            Sample(f.Device, Power, Start.AddMinutes(10), 20.0, "watt"),
            Sample(f.Device, Power, Start.AddMinutes(15), 30.0, "watt"));

        var result = await f.Service.GetStatisticsAsync(f.User.Id, new StatisticsRequest(Start, Start.AddDays(1),
            [new AnalyticsSeriesConfig(f.Device.Id, Power), new AnalyticsSeriesConfig(f.Device.Id, Voltage)], ["stddev", "median", "p95"]));

        var power = result.Rows.Single(r => r.MetricName == Power);
        power.Stddev.Should().BeApproximately(10.0, 1e-9);
        power.Median.Should().Be(20.0);
        power.P95.Should().BeApproximately(29.0, 1e-9);
        var voltage = result.Rows.Single(r => r.MetricName == Voltage);
        voltage.Stddev.Should().BeNull("a sample standard deviation needs two samples");
        (voltage.Median, voltage.P95).Should().Be((230.0, 230.0));
    }

    private sealed record Fixture(
        ReeveDbContext Db, AnalyticsService Service, DeviceTelemetryHourlyQueries Hourly, User User, LogicalDevice Device) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static async Task<Fixture> CreateAsync(string name, TimeSpan? threshold = null)
    {
        var db = await TestDbContextFactory.CreateAsync(name);
        var hourly = new DeviceTelemetryHourlyQueries(db);
        var selector = new AnalyticsSourceSelector(threshold ?? TimeSpan.FromDays(7));
        var service = new AnalyticsService(db, TestAccessContexts.Create(db), selector, hourly, TestAnalyticsMetrics.Create());
        var user = new User(Guid.NewGuid(), name, name, $"{name}@example.com", UserStatus.Active, false);
        db.Users.Add(user);
        db.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, Start));
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, Guid.NewGuid(), "0xHRLY01", "Plug", "Outlet", null, DeviceAvailability.Online, Start);
        await db.SaveChangesAsync();
        return new Fixture(db, service, hourly, user, device);
    }

    private static StatisticsRequest Request(Fixture f, params string[] metrics) =>
        new(Start, Start.AddDays(30), [.. metrics.Select(m => new AnalyticsSeriesConfig(f.Device.Id, m))], ["min", "max", "avg"]);

    private static TelemetrySample Sample(LogicalDevice device, string metric, DateTimeOffset at, double value, string? unit) =>
        new(Guid.NewGuid(), device.Id, at, metric, value, null, null, unit, "normal");

    private static async Task SeedAsync(Fixture f, params TelemetrySample[] samples)
    {
        f.Db.TelemetrySamples.AddRange(samples);
        await f.Db.SaveChangesAsync();
        var connection = (NpgsqlConnection)f.Db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync();
        await using var refresh = connection.CreateCommand();
        refresh.CommandText = "CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL);";
        await refresh.ExecuteNonQueryAsync();
    }
}
