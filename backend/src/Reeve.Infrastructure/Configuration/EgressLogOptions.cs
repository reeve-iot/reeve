using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class EgressLogOptions
{
    public const string SectionName = "EgressLog";

    [Range(1, 3650)]
    public int RetentionDays { get; init; } = 90;

    [Range(1, 1_000_000)]
    public int ChannelCapacity { get; init; } = 10000;

    public TimeSpan FlushWindow { get; init; } = TimeSpan.FromSeconds(2);

    [Range(1, 100_000)]
    public int FlushBatchSize { get; init; } = 100;

    [Range(1, 1_000_000)]
    public int PerHostPerWindowCap { get; init; } = 50;
}
