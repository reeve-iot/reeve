using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.ObservedInstance")]
public sealed record ObservedInstance(
    [property: Id(0)] Guid InstanceId,
    [property: Id(1)] long Incarnation,
    [property: Id(2)] InstanceState State,
    [property: Id(3)] IReadOnlyList<string> SubscribedDeviceTypes);

[GenerateSerializer, Immutable, Alias("reeve.pool.ObservationStamp")]
public sealed record ObservationStamp(
    [property: Id(0)] Guid Activation,
    [property: Id(1)] long Sequence)
{
    public bool Precedes(ObservationStamp later) => Activation == later.Activation && Sequence < later.Sequence;
}

[GenerateSerializer, Immutable, Alias("reeve.pool.PoolObserved")]
public sealed record PoolObserved(
    [property: Id(0)] long Generation,
    [property: Id(1)] string PoolBuild,
    [property: Id(2)] IReadOnlyList<ObservedInstance> Instances,
    [property: Id(3)] ObservationStamp Stamp);
