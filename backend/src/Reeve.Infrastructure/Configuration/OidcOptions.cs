using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class OidcOptions
{
    public const string SectionName = "Authentication:Oidc";

    [Required, MinLength(32)]
    public string StateSigningKey { get; init; } = string.Empty;

    [Required]
    public string CallbackBaseUrl { get; init; } = "http://localhost:5173";

    public bool AllowInsecureMetadata { get; init; } = false;

    public bool AllowPrivateMetadata { get; init; } = false;
}
