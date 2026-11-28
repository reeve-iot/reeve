using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class BootstrapAdminOptions
{
    public const string SectionName = "BootstrapAdmin";

    [Required]
    public string UserName { get; init; } = "admin";

    [Required]
    public string InitialPassword { get; init; } = null!;

    [Required]
    public string DisplayName { get; init; } = "Bootstrap Administrator";

    [EmailAddress]
    public string? Email { get; init; } = "admin@localhost";
}
