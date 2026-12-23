namespace Reeve.Infrastructure.Configuration;

public sealed class TelemetryIngestOptions
{
    public const string SectionName = "TelemetryIngest";

    public TimeSpan SourceTimeWindow { get; set; } = TimeSpan.FromMinutes(2);
}
