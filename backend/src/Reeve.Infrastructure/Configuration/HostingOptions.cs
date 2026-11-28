namespace Reeve.Infrastructure.Configuration;

public sealed class HostingOptions
{
    public const string SectionName = "Hosting";

    public int ShutdownTimeoutSeconds { get; init; } = 204;

    public const string RangeMessage =
        "Hosting:ShutdownTimeoutSeconds must be between 5 and 600; it has to leave room inside the orchestrator's "
        + "own kill deadline.";

    public bool IsInRange => ShutdownTimeoutSeconds is >= 5 and <= 600;

    public int StartupTimeoutSeconds { get; init; } = 300;

    public const string StartupRangeMessage =
        "Hosting:StartupTimeoutSeconds must be between 30 and 3600; below the first load's own retry backoff it ends "
        + "every start, and a longer wait hides a replica that never comes up.";

    public bool IsStartupInRange => StartupTimeoutSeconds is >= 30 and <= 3600;
}
