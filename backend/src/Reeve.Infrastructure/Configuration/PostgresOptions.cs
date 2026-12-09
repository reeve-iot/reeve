using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class PostgresOptions
{
    public const string SectionName = "Database";

    [Required]
    public string Provider { get; set; } = "postgresql";

    [Required]
    public string TimeseriesSchema { get; set; } = "telemetry";

    [Range(1, 600)]
    public int CommandTimeoutSeconds { get; set; } = 30;
}

[OptionsValidator]
public sealed partial class PostgresOptionsAnnotationsValidator : IValidateOptions<PostgresOptions>;
