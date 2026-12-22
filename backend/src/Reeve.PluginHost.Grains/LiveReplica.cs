using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.LiveReplica")]
public sealed record LiveReplica(
    [property: Id(0)] string ReplicaId,
    [property: Id(1)] string Incarnation,
    [property: Id(2)] string? EgressProxyAddress,
    [property: Id(3)] IPoolHostObserver Observer);

[GenerateSerializer, Immutable, Alias("reeve.pool.LiveReplicas")]
public sealed record LiveReplicas(
    [property: Id(0)] bool Complete,
    [property: Id(1)] IReadOnlyList<LiveReplica> Replicas);
