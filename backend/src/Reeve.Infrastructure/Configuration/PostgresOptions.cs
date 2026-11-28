using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class PostgresOptions
{
    public const string SectionName = "Database";

    [Required]
    public string Provider { get; init; } = "postgresql";

    [Required]
    public string TimeseriesSchema { get; init; } = "telemetry";

    [Range(1, 600)]
    public int CommandTimeoutSeconds { get; init; } = 30;
}
