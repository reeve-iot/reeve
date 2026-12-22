using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.ObservedInstance")]
public sealed record ObservedInstance(
    [property: Id(0)] Guid InstanceId,
    [property: Id(1)] long Incarnation,
    [property: Id(2)] InstanceState State,
    [property: Id(3)] StartFailures? Failures = null);

[GenerateSerializer, Immutable, Alias("reeve.pool.StartFailures")]
public sealed record StartFailures(
    [property: Id(0)] int Count,
    [property: Id(1)] DateTimeOffset? NextStartAt);

[GenerateSerializer, Immutable, Alias("reeve.pool.ObservationStamp")]
public sealed record ObservationStamp(
    [property: Id(0)] Guid Lineage,
    [property: Id(1)] long Epoch,
    [property: Id(2)] long Sequence)
{
    public bool Precedes(ObservationStamp later) =>
        Lineage == later.Lineage && (Epoch < later.Epoch || (Epoch == later.Epoch && Sequence < later.Sequence));
}

[GenerateSerializer, Immutable, Alias("reeve.pool.PoolObserved")]
public sealed record PoolObserved(
    [property: Id(0)] long Generation,
    [property: Id(1)] string PoolBuild,
    [property: Id(2)] IReadOnlyList<ObservedInstance> Instances,
    [property: Id(3)] ObservationStamp Stamp);
