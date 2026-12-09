using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class EgressLogOptions
{
    public const string SectionName = "EgressLog";

    [Range(1, 3650)]
    public int RetentionDays { get; set; } = 90;

    [Range(1, 1_000_000)]
    public int ChannelCapacity { get; set; } = 10000;

    public TimeSpan FlushWindow { get; set; } = TimeSpan.FromSeconds(2);

    [Range(1, 100_000)]
    public int FlushBatchSize { get; set; } = 100;

    [Range(1, 1_000_000)]
    public int PerHostPerWindowCap { get; set; } = 50;
}

[OptionsValidator]
public sealed partial class EgressLogOptionsAnnotationsValidator : IValidateOptions<EgressLogOptions>;
