namespace Reeve.Infrastructure.Analytics;

public sealed record class DeviceTelemetryHourlyRow
{
    public DateTimeOffset Bucket { get; init; }

    public Guid LogicalDeviceId { get; init; }

    public string MetricName { get; init; } = string.Empty;

    public string? Unit { get; init; }

    public double? Min { get; init; }

    public double? Avg { get; init; }

    public double? Max { get; init; }

    public double? Sum { get; init; }

    public long Count { get; init; }
}
