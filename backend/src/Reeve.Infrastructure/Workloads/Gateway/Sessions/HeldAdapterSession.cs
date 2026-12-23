using Orleans;

namespace Reeve.Infrastructure.Workloads.Gateway.Sessions;

[GenerateSerializer, Immutable, Alias("reeve.workloads.HeldAdapterSession")]
internal sealed record HeldAdapterSession(
    [property: Id(0)] string ReplicaId,
    [property: Id(1)] DateTimeOffset ReplicaStartedAt,
    [property: Id(2)] Guid SessionId,
    [property: Id(3)] DateTimeOffset ConnectedAt);

[GenerateSerializer, Alias("reeve.workloads.AdapterSessionState")]
internal sealed class AdapterSessionState
{
    [Id(0)]
    public HeldAdapterSession? Held { get; set; }
}
