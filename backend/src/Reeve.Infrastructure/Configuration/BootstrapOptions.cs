using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class BootstrapOptions
{
    public const string SectionName = "Bootstrap";

    [Range(5, 600)]
    public int MaxStartupSeconds { get; set; } = 60;

    [Range(1, 10)]
    public int AutoEngageThreshold { get; set; } = 2;

    public bool WatchdogEnabled { get; set; } = true;
}

[OptionsValidator]
public sealed partial class BootstrapOptionsAnnotationsValidator : IValidateOptions<BootstrapOptions>;
