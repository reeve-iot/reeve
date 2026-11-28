using System.Globalization;

namespace Reeve.Mobile.Core.Devices;

public readonly record struct ChartReadout(string TimeLabel, string ValueLabel, double Fraction);

public sealed class HistoryChartAxis
{
    private static readonly TimeSpan ClockTimeThreshold = TimeSpan.FromHours(36);

    private readonly HistoryChartSeries series;

    private HistoryChartAxis(HistoryChartSeries series, IReadOnlyList<string> valueLabels, IReadOnlyList<string> timeLabels)
    {
        this.series = series;
        ValueLabels = valueLabels;
        TimeLabels = timeLabels;
    }

    public static HistoryChartAxis Empty { get; } = new(HistoryChartSeries.Empty, [], []);

    public IReadOnlyList<string> ValueLabels { get; }

    public IReadOnlyList<string> TimeLabels { get; }

    public bool HasPoints => series.Points.Count > 0;

    public static HistoryChartAxis For(HistoryChartSeries series)
    {
        ArgumentNullException.ThrowIfNull(series);

        var points = series.Points;
        if (points.Count == 0)
        {
            return Empty;
        }

        var mid = (series.Min + series.Max) / 2d;
        var valueLabels = new[]
        {
            CanonicalValueFormatter.Number(series.Max, series.Unit),
            CanonicalValueFormatter.Number(mid, series.Unit),
            CanonicalValueFormatter.Number(series.Min, series.Unit),
        };

        var span = points[^1].Time - points[0].Time;
        var format = span < ClockTimeThreshold ? "HH:mm" : "d MMM";

        var timeLabels = new string[4];
        for (var i = 0; i < 4; i++)
        {
            var index = (int)Math.Round(i * (points.Count - 1) / 3d, MidpointRounding.AwayFromZero);
            timeLabels[i] = i == 3
                ? "now"
                : points[index].Time.ToLocalTime().ToString(format, CultureInfo.CurrentCulture);
        }

        return new HistoryChartAxis(series, valueLabels, timeLabels);
    }

    public ChartReadout? At(double fraction)
    {
        var points = series.Points;
        if (points.Count == 0)
        {
            return null;
        }

        var clamped = Math.Clamp(fraction, 0d, 1d);
        var index = points.Count == 1
            ? 0
            : (int)Math.Round(clamped * (points.Count - 1), MidpointRounding.AwayFromZero);

        var point = points[index];
        var span = points[^1].Time - points[0].Time;

        var format = span < ClockTimeThreshold ? "HH:mm" : "d MMM HH:mm";

        return new ChartReadout(
            point.Time.ToLocalTime().ToString(format, CultureInfo.CurrentCulture),
            CanonicalValueFormatter.Number(point.Value, series.Unit),
            points.Count == 1 ? 0.5d : (double)index / (points.Count - 1));
    }
}
