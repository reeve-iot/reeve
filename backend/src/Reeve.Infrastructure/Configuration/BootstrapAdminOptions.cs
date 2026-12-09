using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class BootstrapAdminOptions
{
    public const string SectionName = "BootstrapAdmin";

    [Required]
    public string UserName { get; set; } = "admin";

    [Required]
    public string InitialPassword { get; set; } = null!;

    [Required]
    public string DisplayName { get; set; } = "Bootstrap Administrator";

    [EmailAddress]
    public string? Email { get; set; } = "admin@localhost";
}

[OptionsValidator]
public sealed partial class BootstrapAdminOptionsAnnotationsValidator : IValidateOptions<BootstrapAdminOptions>;
