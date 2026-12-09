using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class AnalyticsOptions
{
    public const string SectionName = "Analytics";

    [Range(1, 36500)]
    public int RawRetentionDays { get; set; } = 90;

    [Range(1, 36500)]
    public int HourlyRetentionDays { get; set; } = 1825;

    [Range(1, 365)]
    public int RoutingThresholdDays { get; set; } = 7;
}

[OptionsValidator]
public sealed partial class AnalyticsOptionsAnnotationsValidator : IValidateOptions<AnalyticsOptions>;
