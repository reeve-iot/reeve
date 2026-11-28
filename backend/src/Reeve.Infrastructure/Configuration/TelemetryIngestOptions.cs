namespace Reeve.Infrastructure.Configuration;

public sealed class TelemetryIngestOptions
{
    public const string SectionName = "TelemetryIngest";

    public TimeSpan SourceTimeWindow { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan CopyDedupWindow { get; init; } = TimeSpan.FromSeconds(3);

    public TimeSpan CopyClaimCommitWindow { get; init; } = TimeSpan.FromSeconds(30);
}
