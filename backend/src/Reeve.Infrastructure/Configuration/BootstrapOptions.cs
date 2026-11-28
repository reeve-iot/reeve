using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class BootstrapOptions
{
    public const string SectionName = "Bootstrap";

    [Range(5, 600)]
    public int MaxStartupSeconds { get; init; } = 60;

    [Range(1, 10)]
    public int AutoEngageThreshold { get; init; } = 2;

    public bool WatchdogEnabled { get; init; } = true;
}
