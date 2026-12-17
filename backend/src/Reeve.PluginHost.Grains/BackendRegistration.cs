using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable]
public sealed record BackendRegistration(
    [property: Id(0)] string ReplicaId,
    [property: Id(1)] string EgressProxyAddress,
    [property: Id(2)] IPoolHostObserver Observer);
