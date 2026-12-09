using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class RedisOptions
{
    public const string SectionName = "Redis";

    [Required]
    public string ConnectionString { get; set; } = string.Empty;

    [Range(1, 365)]
    public int SessionLifetimeDays { get; set; } = 30;

    public int SessionSlideIntervalMinutes { get; set; } = 60;

    [Range(0, 600)]
    public int StartupWaitSeconds { get; set; } = 90;
}

[OptionsValidator]
public sealed partial class RedisOptionsAnnotationsValidator : IValidateOptions<RedisOptions>;
