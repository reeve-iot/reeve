using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class JwtOptions
{
    public const string SectionName = "Authentication:Jwt";

    [Required]
    public string Issuer { get; init; } = "Reeve.Api";

    [Required]
    public string Audience { get; init; } = "Reeve.Clients";

    [Required]
    [MinLength(32)]
    public string SigningKey { get; init; } = "dev-only-signing-key-change-before-production";

    [Range(1, 1440)]
    public int AccessTokenLifetimeMinutes { get; init; } = 15;

    [Range(1, 365)]
    public int RefreshTokenLifetimeDays { get; init; } = 30;

    [Range(1, 60)]
    public int BootstrapChangeTokenLifetimeMinutes { get; init; } = 10;
}
