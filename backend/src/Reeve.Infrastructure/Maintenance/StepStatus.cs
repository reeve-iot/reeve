using Orleans;

namespace Reeve.Infrastructure.Maintenance;

[GenerateSerializer, Immutable, Alias("reeve.maintenance.StepStatus")]
public sealed record StepStatus(
    [property: Id(0)] string Name,
    [property: Id(1)] DateTimeOffset? LastSuccess,
    [property: Id(2)] DateTimeOffset? FailingSince,
    [property: Id(3)] string? LastError,
    [property: Id(4)] bool Running,
    [property: Id(5)] DateTimeOffset? NextDue);
