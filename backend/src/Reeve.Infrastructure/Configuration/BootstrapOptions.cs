using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class BootstrapOptions
{
    public const string SectionName = "Bootstrap";

    [Range(1, 10)]
    public int AutoEngageThreshold { get; set; } = 2;
}

[OptionsValidator]
public sealed partial class BootstrapOptionsAnnotationsValidator : IValidateOptions<BootstrapOptions>;
