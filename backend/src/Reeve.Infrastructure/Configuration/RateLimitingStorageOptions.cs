using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class RateLimitingStorageOptions
{
    public const string SectionName = "RateLimiting";

    [Required]
    [RegularExpression("^[A-Za-z0-9_:-]+$")]
    public string KeyPrefix { get; set; } = "ratelimit";
}

[OptionsValidator]
public sealed partial class RateLimitingStorageOptionsAnnotationsValidator : IValidateOptions<RateLimitingStorageOptions>;
