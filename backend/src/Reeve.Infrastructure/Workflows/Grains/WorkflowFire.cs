using Orleans;

namespace Reeve.Infrastructure.Workflows.Grains;

[GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowFire")]
public sealed record WorkflowFire(
    [property: Id(0)] string Key,
    [property: Id(1)] TimeSpan Window,
    [property: Id(2)] string? Holder);
