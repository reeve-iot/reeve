using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class JwtOptions
{
    public const string SectionName = "Authentication:Jwt";

    [Required]
    public string Issuer { get; set; } = "Reeve.Api";

    [Required]
    public string Audience { get; set; } = "Reeve.Clients";

    [Required]
    [MinLength(32)]
    public string SigningKey { get; set; } = "dev-only-signing-key-change-before-production";

    [Range(1, 1440)]
    public int AccessTokenLifetimeMinutes { get; set; } = 15;

    [Range(1, 365)]
    public int RefreshTokenLifetimeDays { get; set; } = 30;

    [Range(1, 60)]
    public int BootstrapChangeTokenLifetimeMinutes { get; set; } = 10;
}

[OptionsValidator]
public sealed partial class JwtOptionsAnnotationsValidator : IValidateOptions<JwtOptions>;
