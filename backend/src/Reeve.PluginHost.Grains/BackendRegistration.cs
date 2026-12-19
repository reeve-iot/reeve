using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.BackendRegistration")]
public sealed record BackendRegistration(
    [property: Id(0)] string ReplicaId,
    [property: Id(1)] string? EgressProxyAddress,
    [property: Id(2)] IPoolHostObserver Observer,
    [property: Id(3)] string Incarnation = "");
