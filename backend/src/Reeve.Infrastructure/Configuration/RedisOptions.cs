using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class RedisOptions
{
    public const string SectionName = "Redis";

    [Required]
    public string ConnectionString { get; init; } = string.Empty;

    [Range(1, 365)]
    public int SessionLifetimeDays { get; init; } = 30;

    public int SessionSlideIntervalMinutes { get; init; } = 60;

    [Range(0, 600)]
    public int StartupWaitSeconds { get; init; } = 90;
}
