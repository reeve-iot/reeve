using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.ObservedInstance")]
public sealed record ObservedInstance(
    [property: Id(0)] Guid InstanceId,
    [property: Id(1)] long Incarnation,
    [property: Id(2)] InstanceState State,
    [property: Id(3)] IReadOnlyList<string> SubscribedDeviceTypes);

[GenerateSerializer, Immutable, Alias("reeve.pool.PoolObserved")]
public sealed record PoolObserved(
    [property: Id(0)] long Generation,
    [property: Id(1)] string PoolBuild,
    [property: Id(2)] IReadOnlyList<ObservedInstance> Instances);
