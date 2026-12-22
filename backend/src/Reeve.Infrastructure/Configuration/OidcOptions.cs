using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class OidcOptions
{
    public const string SectionName = "Authentication:Oidc";

    [Required, MinLength(32)]
    public string StateSigningKey { get; set; } = string.Empty;

    [Required]
    public string CallbackBaseUrl { get; set; } = "http://localhost:5173";

    public bool AllowInsecureMetadata { get; set; } = false;

    public bool AllowPrivateMetadata { get; set; } = false;

    public bool AdministratorPasswordSignIn { get; set; } = false;
}

[OptionsValidator]
public sealed partial class OidcOptionsAnnotationsValidator : IValidateOptions<OidcOptions>;
