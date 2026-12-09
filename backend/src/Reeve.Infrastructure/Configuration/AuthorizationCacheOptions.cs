using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class AuthorizationCacheOptions
{
    public const string SectionName = "Authorization:Cache";

    [Range(typeof(TimeSpan), "00:00:00.100", "00:05:00", ParseLimitsInInvariantCulture = true)]
    public TimeSpan AccessContextTtl { get; set; } = TimeSpan.FromSeconds(5);
}

[OptionsValidator]
public sealed partial class AuthorizationCacheOptionsAnnotationsValidator : IValidateOptions<AuthorizationCacheOptions>;
