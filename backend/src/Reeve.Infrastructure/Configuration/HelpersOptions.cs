namespace Reeve.Infrastructure.Configuration;

public sealed class HelpersOptions
{
    public const string SectionName = "Helpers";

    public int MaxHelpers { get; init; } = 500;

    public int WorkerMaxParallel { get; init; } = 4;

    public TimeSpan TimeTickInterval =>
        TimeTickIntervalSeconds > 0 ? TimeSpan.FromSeconds(TimeTickIntervalSeconds) : Timeout.InfiniteTimeSpan;

    public int TimeTickIntervalSeconds { get; init; } = 60;
}
