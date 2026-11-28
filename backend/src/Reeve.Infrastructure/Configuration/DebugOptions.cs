using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class DebugOptions
{
    public const string SectionName = "Debug";

    [Range(1, 365)]
    public int SnapshotRetentionDays { get; init; } = 7;

    [Range(30, 3600)]
    public int OrphanedSessionTimeoutSeconds { get; init; } = 300;
}
