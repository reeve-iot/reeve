using Orleans;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

[GenerateSerializer, Immutable, Alias("reeve.backend.PoolApplied")]
internal abstract record PoolApplied
{
    private protected PoolApplied()
    {
    }

    [GenerateSerializer, Immutable, Alias("reeve.backend.PoolApplied.Observed")]
    public sealed record Observed(
        [property: Id(0)] PoolObserved Observation,
        [property: Id(1)] IReadOnlyList<RefusedInstance> Refused,
        [property: Id(2)] IReadOnlyList<UnreadyInstance> Unready,
        [property: Id(3)] IReadOnlyList<Guid> Held) : PoolApplied;

    [GenerateSerializer, Immutable, Alias("reeve.backend.PoolApplied.NotConnected")]
    public sealed record NotConnected : PoolApplied;
}

[GenerateSerializer, Immutable, Alias("reeve.backend.RefusedInstance")]
internal sealed record RefusedInstance(
    [property: Id(0)] Guid InstanceId,
    [property: Id(1)] string PluginTypeId,
    [property: Id(2)] string Text);

[GenerateSerializer, Immutable, Alias("reeve.backend.UnreadyInstance")]
internal sealed record UnreadyInstance(
    [property: Id(0)] Guid InstanceId,
    [property: Id(1)] string PluginTypeId,
    [property: Id(2)] string Reason);
