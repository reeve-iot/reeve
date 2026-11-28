using Reeve.Contracts;

namespace Reeve.Mobile.Core.Devices;

public readonly record struct ChartPoint(DateTimeOffset Time, double Value);

public sealed record HistoryChartSeries(
    IReadOnlyList<ChartPoint> Points,
    double Mean,
    double Min,
    double Max,
    string? Unit)
{
    public static HistoryChartSeries Empty { get; } = new([], 0, 0, 0, null);

    public static HistoryChartSeries FromTelemetry(IEnumerable<DeviceTelemetrySampleResponse> samples, string metricName)
    {
        ArgumentNullException.ThrowIfNull(samples);

        var matching = samples
            .Where(sample =>
                sample.NumericValue is not null &&
                string.Equals(sample.MetricName, metricName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(sample => sample.RecordedAtUtc)
            .ToArray();

        if (matching.Length == 0)
        {
            return Empty;
        }

        var points = matching
            .Select(sample => new ChartPoint(sample.RecordedAtUtc, sample.NumericValue!.Value))
            .ToArray();

        var unit = matching.FirstOrDefault(sample => sample.Unit is not null)?.Unit;

        return Summarise(points, unit);
    }

    public static HistoryChartSeries FromChart(ChartSeriesResult series)
    {
        ArgumentNullException.ThrowIfNull(series);

        var points = series.Points
            .OrderBy(point => point.Bucket)
            .Select(point => new ChartPoint(point.Bucket, point.Value))
            .ToArray();

        return points.Length == 0
            ? Empty with { Unit = series.Unit }
            : Summarise(points, series.Unit);
    }

    private static HistoryChartSeries Summarise(IReadOnlyList<ChartPoint> points, string? unit)
    {
        var min = points[0].Value;
        var max = points[0].Value;
        var sum = 0.0;
        foreach (var point in points)
        {
            if (point.Value < min)
            {
                min = point.Value;
            }

            if (point.Value > max)
            {
                max = point.Value;
            }

            sum += point.Value;
        }

        return new HistoryChartSeries(points, sum / points.Count, min, max, unit);
    }
}
