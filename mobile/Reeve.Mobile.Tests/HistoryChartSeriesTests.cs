using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class HistoryChartSeriesTests
{
    private static DateTimeOffset T(int minutes) => new DateTimeOffset(2026, 7, 23, 12, 0, 0, TimeSpan.Zero).AddMinutes(minutes);

    private static DeviceTelemetrySampleResponse Sample(string metric, double? value, DateTimeOffset at, string? unit = "°C") =>
        new(Guid.NewGuid(), at, metric, value, null, null, unit, "good");

    [Fact]
    public void FromTelemetry_filters_nulls_orders_by_time_and_computes_stats()
    {
        var samples = new[]
        {
            Sample("temperature", 20, T(30)),
            Sample("temperature", null, T(10)),
            Sample("temperature", 10, T(0)),
            Sample("humidity", 99, T(5)),
            Sample("temperature", 30, T(20)),
        };

        var series = HistoryChartSeries.FromTelemetry(samples, "temperature");

        series.Points.Select(p => p.Value).Should().Equal(10, 30, 20);
        series.Points.Select(p => p.Time).Should().Equal(T(0), T(20), T(30));
        series.Min.Should().Be(10);
        series.Max.Should().Be(30);
        series.Mean.Should().Be(20);
        series.Unit.Should().Be("°C");
    }

    [Fact]
    public void FromTelemetry_with_no_matching_samples_is_empty()
    {
        var samples = new[] { Sample("humidity", 55, T(0)) };

        var series = HistoryChartSeries.FromTelemetry(samples, "temperature");

        series.Points.Should().BeEmpty();
        series.Mean.Should().Be(0);
        series.Min.Should().Be(0);
        series.Max.Should().Be(0);
    }

    [Fact]
    public void FromTelemetry_single_point_sets_mean_min_max_to_that_value()
    {
        var samples = new[] { Sample("temperature", 21.5, T(0)) };

        var series = HistoryChartSeries.FromTelemetry(samples, "temperature");

        series.Points.Should().ContainSingle().Which.Value.Should().Be(21.5);
        series.Mean.Should().Be(21.5);
        series.Min.Should().Be(21.5);
        series.Max.Should().Be(21.5);
    }

    [Fact]
    public void FromChart_computes_stats_over_bucketed_points_in_time_order()
    {
        var chart = new ChartSeriesResult(
            Guid.NewGuid(), "Sensor", "temperature", "Temperature", "°C",
            new[]
            {
                new ChartDataPoint(T(120), 24),
                new ChartDataPoint(T(0), 18),
                new ChartDataPoint(T(60), 30),
            });

        var series = HistoryChartSeries.FromChart(chart);

        series.Points.Select(p => p.Value).Should().Equal(18, 30, 24);
        series.Min.Should().Be(18);
        series.Max.Should().Be(30);
        series.Mean.Should().Be(24);
        series.Unit.Should().Be("°C");
    }

    [Fact]
    public void FromChart_with_no_points_is_empty_but_keeps_the_unit()
    {
        var chart = new ChartSeriesResult(Guid.NewGuid(), "Sensor", "temperature", "Temperature", "°C", []);

        var series = HistoryChartSeries.FromChart(chart);

        series.Points.Should().BeEmpty();
        series.Mean.Should().Be(0);
        series.Min.Should().Be(0);
        series.Max.Should().Be(0);
        series.Unit.Should().Be("°C");
    }

    [Fact]
    public void Empty_has_no_points_and_zeroed_stats()
    {
        HistoryChartSeries.Empty.Points.Should().BeEmpty();
        HistoryChartSeries.Empty.Mean.Should().Be(0);
        HistoryChartSeries.Empty.Min.Should().Be(0);
        HistoryChartSeries.Empty.Max.Should().Be(0);
        HistoryChartSeries.Empty.Unit.Should().BeNull();
    }
}
