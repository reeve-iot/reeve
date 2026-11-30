using System.Globalization;
using AwesomeAssertions;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class HistoryChartAxisTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 7, 20, 6, 0, 0, TimeSpan.Zero);

    private static HistoryChartSeries Series(string? unit, params (int MinutesAfterAnchor, double Value)[] samples)
    {
        var points = samples.Select(s => new ChartPoint(Anchor.AddMinutes(s.MinutesAfterAnchor), s.Value)).ToArray();
        return new HistoryChartSeries(
            points,
            points.Average(p => p.Value),
            points.Min(p => p.Value),
            points.Max(p => p.Value),
            unit);
    }

    private static string Local(DateTimeOffset utc, string format) =>
        utc.ToLocalTime().ToString(format, CultureInfo.CurrentCulture);

    [Fact]
    public void The_value_axis_reads_max_middle_min_with_the_unit()
    {
        var axis = HistoryChartAxis.For(Series("celsius", (0, 18), (60, 21), (120, 26)));

        axis.ValueLabels.Should().Equal("26\u00a0°C", "22\u00a0°C", "18\u00a0°C");
    }

    [Fact]
    public void A_flat_series_still_carries_a_scale()
    {
        var axis = HistoryChartAxis.For(Series("percent", (0, 40), (60, 40)));

        axis.ValueLabels.Should().Equal("40\u00a0%", "40\u00a0%", "40\u00a0%");
    }

    [Fact]
    public void The_time_axis_comes_from_the_plotted_points_not_from_a_constant()
    {
        var series = Series("celsius", (0, 18), (60, 19), (120, 20), (180, 21));
        var axis = HistoryChartAxis.For(series);

        axis.TimeLabels.Should().HaveCount(4);
        axis.TimeLabels[0].Should().Be(Local(Anchor, "HH:mm"));
        axis.TimeLabels[1].Should().Be(Local(Anchor.AddMinutes(60), "HH:mm"));
        axis.TimeLabels[2].Should().Be(Local(Anchor.AddMinutes(120), "HH:mm"));
        axis.TimeLabels[3].Should().Be("now", "the newest sample is the one label that always reads now");
    }

    [Fact]
    public void A_week_long_series_reads_as_dates_rather_than_clock_times()
    {
        var series = Series("celsius", (0, 18), (60 * 24 * 2, 19), (60 * 24 * 4, 20), (60 * 24 * 6, 21));
        var axis = HistoryChartAxis.For(series);

        axis.TimeLabels[0].Should().Be(Local(Anchor, "d MMM"));
        axis.TimeLabels[0].Should().NotContain(":");
    }

    [Fact]
    public void Scrubbing_names_the_sample_under_the_finger()
    {
        var series = Series("celsius", (0, 18), (60, 19), (120, 20), (180, 21));
        var axis = HistoryChartAxis.For(series);

        var readout = axis.At(0d);
        readout.Should().NotBeNull();
        readout!.Value.ValueLabel.Should().Be("18\u00a0°C");
        readout.Value.TimeLabel.Should().Be(Local(Anchor, "HH:mm"));

        axis.At(1d)!.Value.ValueLabel.Should().Be("21\u00a0°C");
        axis.At(0.34d)!.Value.ValueLabel.Should().Be("19\u00a0°C");
    }

    [Fact]
    public void A_scrubbed_reading_on_a_long_window_names_its_day_too()
    {
        var series = Series("celsius", (0, 18), (60 * 24 * 3, 19), (60 * 24 * 6, 20));
        var axis = HistoryChartAxis.For(series);

        axis.At(0d)!.Value.TimeLabel.Should().Be(Local(Anchor, "d MMM HH:mm"));
    }

    [Fact]
    public void A_drag_that_runs_off_the_plot_keeps_reporting_the_end_sample()
    {
        var axis = HistoryChartAxis.For(Series("celsius", (0, 18), (60, 19), (120, 20)));

        axis.At(-0.4d)!.Value.ValueLabel.Should().Be("18\u00a0°C");
        axis.At(3.2d)!.Value.ValueLabel.Should().Be("20\u00a0°C");
    }

    [Fact]
    public void The_readout_fraction_points_at_the_sample_it_names()
    {
        var axis = HistoryChartAxis.For(Series("celsius", (0, 18), (60, 19), (120, 20), (180, 21), (240, 22)));

        axis.At(0.5d)!.Value.Fraction.Should().Be(0.5d);
        axis.At(0d)!.Value.Fraction.Should().Be(0d);
        axis.At(1d)!.Value.Fraction.Should().Be(1d);
    }

    [Fact]
    public void A_single_point_series_is_scaled_and_scrubbable()
    {
        var axis = HistoryChartAxis.For(Series("celsius", (0, 21)));

        axis.HasPoints.Should().BeTrue();
        axis.At(0.7d)!.Value.ValueLabel.Should().Be("21\u00a0°C");
        axis.At(0.7d)!.Value.Fraction.Should().Be(0.5d, "a lone point is drawn mid-plot");
    }

    [Fact]
    public void An_empty_series_has_no_scale_and_no_readings()
    {
        var axis = HistoryChartAxis.For(HistoryChartSeries.Empty);

        axis.HasPoints.Should().BeFalse();
        axis.ValueLabels.Should().BeEmpty();
        axis.TimeLabels.Should().BeEmpty();
        axis.At(0.5d).Should().BeNull();
    }
}
