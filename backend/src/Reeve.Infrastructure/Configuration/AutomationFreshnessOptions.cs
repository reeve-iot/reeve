namespace Reeve.Infrastructure.Configuration;

public sealed class AutomationFreshnessOptions
{
    public const string SectionName = "Automations:Freshness";

    public int StaleTtlSeconds { get; init; } = 120;

    public TimeSpan StaleTtl => StaleTtlSeconds <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(StaleTtlSeconds);

    public int PresenceLabelTtlSeconds { get; init; } = 900;

    public TimeSpan PresenceLabelTtl => PresenceLabelTtlSeconds <= 0 ? TimeSpan.FromSeconds(900) : TimeSpan.FromSeconds(PresenceLabelTtlSeconds);

    public int SensorLabelTtlSeconds { get; init; } = 1800;

    public TimeSpan SensorLabelTtl => SensorLabelTtlSeconds <= 0 ? TimeSpan.FromSeconds(1800) : TimeSpan.FromSeconds(SensorLabelTtlSeconds);

    public int SilentAfterSeconds { get; init; } = 86400;

    public TimeSpan SilentAfter => SilentAfterSeconds <= 0 ? TimeSpan.FromHours(24) : TimeSpan.FromSeconds(SilentAfterSeconds);
}
