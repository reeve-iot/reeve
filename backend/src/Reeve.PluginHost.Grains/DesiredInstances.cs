using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.DesiredInstance")]
public sealed record DesiredInstance(
    [property: Id(0)] Guid InstanceId,
    [property: Id(1)] InstanceBuild Build);

[GenerateSerializer, Immutable, Alias("reeve.pool.DesiredInstances")]
public sealed record DesiredInstances(
    [property: Id(0)] long Generation,
    [property: Id(1)] IReadOnlyList<DesiredInstance> Instances)
{
    [Id(2)]
    public IReadOnlyList<Guid> Unready { get; init; } = [];
}
