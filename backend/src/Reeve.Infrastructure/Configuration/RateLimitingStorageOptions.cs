using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class RateLimitingStorageOptions
{
    public const string SectionName = "RateLimiting";

    [Required]
    [RegularExpression("^[A-Za-z0-9_:-]+$")]
    public string KeyPrefix { get; init; } = "ratelimit";
}
