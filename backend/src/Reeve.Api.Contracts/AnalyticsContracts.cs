using System.Text.Json.Serialization;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Contracts;

public sealed record AnalyticsSeriesConfig(
    [property: JsonPropertyName("deviceId")] Guid LogicalDeviceId,
    string MetricName);

public sealed record HistoricalChartRequest(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    IReadOnlyCollection<AnalyticsSeriesConfig> Series);

public sealed record ChartDataPoint(
    DateTimeOffset Bucket,
    double Value);

/// <summary>How a chart series is drawn between its points. The server decides it from the reading's controllability.</summary>
public static class ChartInterpolation
{
    /// <summary>A commanded value: it holds until the next report, and its points sit at the report's own time.</summary>
    public const string Step = "step";

    /// <summary>A measurement: each point is the average of its bucket, and the line is smoothed.</summary>
    public const string Linear = "linear";
}

/// <summary>A step series' points are each bucket's last value, and <c>CarryIn</c> is its value before the window, stamped at the
/// window start. <c>HeldUntilUtc</c> is where the last value may be drawn to: the earlier of the window end and the last report.</summary>
public sealed record ChartSeriesResult(
    [property: JsonPropertyName("deviceId")] Guid LogicalDeviceId,
    [property: JsonPropertyName("deviceFriendlyName")] string LogicalDeviceFriendlyName,
    string MetricName,
    string? DisplayName,
    string? Unit,
    IReadOnlyCollection<ChartDataPoint> Points,
    string Interpolation = ChartInterpolation.Linear,
    ChartDataPoint? CarryIn = null,
    DateTimeOffset? HeldUntilUtc = null)
{
    /// <summary>A cumulative energy counter's use per bucket, in watt-hours; null for any other series.</summary>
    public IReadOnlyCollection<ChartDataPoint>? Use { get; init; }
}

public sealed record HistoricalChartResponse(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    string BucketInterval,
    IReadOnlyCollection<ChartSeriesResult> Series);

public sealed record StatisticsRequest(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    IReadOnlyCollection<AnalyticsSeriesConfig> Series,
    IReadOnlyCollection<string> Metrics);

public sealed record StatisticsRowResult(
    [property: JsonPropertyName("deviceId")] Guid LogicalDeviceId,
    [property: JsonPropertyName("deviceFriendlyName")] string LogicalDeviceFriendlyName,
    string MetricName,
    string? DisplayName,
    string? Unit,
    long Count,
    double? Min,
    double? Max,
    double? Avg,
    double? Stddev,
    double? Median,
    double? P95,
    double? Sum,
    double? First,
    double? Last,
    double? Range)
{
    /// <summary>A counter's use over the window in watt-hours, when <c>use</c> is asked for; null if the readings cannot state one.</summary>
    public double? Use { get; init; }
}

public sealed record StatisticsResponse(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    IReadOnlyCollection<string> Metrics,
    IReadOnlyCollection<StatisticsRowResult> Rows);

public sealed record NumericDevicePropertyResponse(
    [property: JsonPropertyName("deviceId")] Guid LogicalDeviceId,
    [property: JsonPropertyName("deviceFriendlyName")] string LogicalDeviceFriendlyName,
    string MetricName,
    string DisplayName,
    string? Unit)
{
    /// <summary>The catalogue role of the capability (Control/Reading by controllability when it declares none); null for a key
    /// the catalogue does not declare.</summary>
    public CapabilityRole? Role { get; init; }
}
