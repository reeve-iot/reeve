using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Configuration;

public sealed class TriggerRunOptions
{
    public const string SectionName = "Automations:TriggerRuns";

    [Range(1, 256)]
    public int MaxConcurrent { get; set; } = 32;

    [Range(1, 1_000_000)]
    public int QueueCapacity { get; set; } = 1_000;

    [Range(1, 300)]
    public int AdmissionOrderWaitSeconds { get; set; } = 30;
}

[OptionsValidator]
public sealed partial class TriggerRunOptionsAnnotationsValidator : IValidateOptions<TriggerRunOptions>;
