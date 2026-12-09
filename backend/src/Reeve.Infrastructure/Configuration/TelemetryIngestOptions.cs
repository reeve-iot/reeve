namespace Reeve.Infrastructure.Configuration;

public sealed class TelemetryIngestOptions
{
    public const string SectionName = "TelemetryIngest";

    public TimeSpan SourceTimeWindow { get; set; } = TimeSpan.FromMinutes(2);

    public TimeSpan CopyDedupWindow { get; set; } = TimeSpan.FromSeconds(3);

    public TimeSpan CopyClaimCommitWindow { get; set; } = TimeSpan.FromSeconds(30);
}
