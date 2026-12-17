using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable]
public sealed record ObservedInstance(
    [property: Id(0)] Guid InstanceId,
    [property: Id(1)] InstanceState State,
    [property: Id(2)] IReadOnlyList<string> SubscribedDeviceTypes);

[GenerateSerializer, Immutable]
public sealed record PoolObserved(
    [property: Id(0)] string PoolBuild,
    [property: Id(1)] IReadOnlyList<ObservedInstance> Instances);
