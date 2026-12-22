using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Plugins.ConfigFlow;

public sealed class ConfigFlowOptions
{
    public const string SectionName = "ConfigFlow";

    [Range(60, 86400)]
    public int TtlSeconds { get; set; } = 1800;

    [Range(1000, 300000)]
    public int SubmitTimeoutMs { get; set; } = 30000;

    [Range(1000, 600000)]
    public int PollingSubmitTimeoutMs { get; set; } = 180000;

    [Range(100, 60000)]
    public int EndHookTimeoutMs { get; set; } = 5000;
}
