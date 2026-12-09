using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class DebugOptions
{
    public const string SectionName = "Debug";

    [Range(1, 365)]
    public int SnapshotRetentionDays { get; set; } = 7;

    [Range(30, 3600)]
    public int OrphanedSessionTimeoutSeconds { get; set; } = 300;
}

[OptionsValidator]
public sealed partial class DebugOptionsAnnotationsValidator : IValidateOptions<DebugOptions>;
