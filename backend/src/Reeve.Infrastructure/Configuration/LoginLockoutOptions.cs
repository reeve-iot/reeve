using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class LoginLockoutOptions
{
    public const string SectionName = "Auth:Lockout";

    [Range(1, 1000)]
    public int MaxAttempts { get; init; } = 5;

    [Range(60, 86400)]
    public int DurationSeconds { get; init; } = 900;

    public bool Enabled { get; init; } = true;
}
