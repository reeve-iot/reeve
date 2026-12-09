using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class LoginLockoutOptions
{
    public const string SectionName = "Auth:Lockout";

    [Range(1, 1000)]
    public int MaxAttempts { get; set; } = 5;

    [Range(60, 86400)]
    public int DurationSeconds { get; set; } = 900;

    public bool Enabled { get; set; } = true;
}

[OptionsValidator]
public sealed partial class LoginLockoutOptionsAnnotationsValidator : IValidateOptions<LoginLockoutOptions>;
