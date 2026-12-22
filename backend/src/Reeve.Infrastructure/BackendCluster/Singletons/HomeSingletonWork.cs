using Orleans;

namespace Reeve.Infrastructure.BackendCluster.Singletons;

[GenerateSerializer, Immutable, Alias("reeve.backend.HomeSingletonWork")]
public sealed record HomeSingletonWork(
    [property: Id(0)] string Name,
    [property: Id(1)] DateTimeOffset? LastSuccess,
    [property: Id(2)] string? LastError);
