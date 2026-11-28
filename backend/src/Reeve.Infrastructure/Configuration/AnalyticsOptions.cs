using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class AnalyticsOptions
{
    public const string SectionName = "Analytics";

    [Range(1, 36500)]
    public int RawRetentionDays { get; init; } = 90;

    [Range(1, 36500)]
    public int HourlyRetentionDays { get; init; } = 1825;

    [Range(1, 365)]
    public int RoutingThresholdDays { get; init; } = 7;
}
