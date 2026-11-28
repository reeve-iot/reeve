using System.ComponentModel.DataAnnotations;

namespace Reeve.Infrastructure.Configuration;

public sealed class TriggerRunOptions
{
    public const string SectionName = "Automations:TriggerRuns";

    [Range(1, 256)]
    public int MaxConcurrent { get; init; } = 32;

    [Range(1, 1_000_000)]
    public int QueueCapacity { get; init; } = 1_000;

    [Range(1, 300)]
    public int AdmissionOrderWaitSeconds { get; init; } = 30;
}
