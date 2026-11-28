using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Plugins.ConfigFlow;

public sealed class ConfigFlowOptions
{
    public const string SectionName = "ConfigFlow";

    [Range(60, 86400)]
    public int TtlSeconds { get; set; } = 1800;

    [Range(1, 100)]
    public int MaxConcurrentPerUser { get; set; } = 5;

    [Range(1000, 300000)]
    public int SubmitTimeoutMs { get; set; } = 30000;

    [Range(1000, 600000)]
    public int PollingSubmitTimeoutMs { get; set; } = 180000;

    [Range(10, 3600)]
    public int ReconciliationIntervalSeconds { get; set; } = 60;

    [Range(100, 60000)]
    public int EndHookTimeoutMs { get; set; } = 5000;

    [Range(60, 86400)]
    public int ExpiryBackstopSeconds { get; set; } = 3600;

    [Range(1, 10000)]
    public int SweepBatchSize { get; set; } = 200;

    public TimeSpan StateLifetime(TimeSpan logical) => logical + TimeSpan.FromSeconds(ExpiryBackstopSeconds);

    public TimeSpan EndClaimTtl() =>
        StateLifetime(TimeSpan.FromSeconds(TtlSeconds)) + TimeSpan.FromSeconds(ExpiryBackstopSeconds);
}
