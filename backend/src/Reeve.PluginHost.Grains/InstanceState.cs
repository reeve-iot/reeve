using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.InstanceState")]
public abstract record InstanceState
{
    private protected InstanceState()
    {
    }

    [GenerateSerializer, Immutable, Alias("reeve.pool.InstanceState.Starting")]
    public sealed record Starting : InstanceState;

    [GenerateSerializer, Immutable, Alias("reeve.pool.InstanceState.Running")]
    public sealed record Running(
        [property: Id(0)] IReadOnlyList<string> Contracts,
        [property: Id(1)] InstanceBuild LoadedBuild,
        [property: Id(2)] ReadOnlyMemory<byte> Facts,
        [property: Id(3)] InstanceHealth Health,
        [property: Id(4)] long Incarnation,
        [property: Id(5)] string? HomeReplicaId = null,
        [property: Id(6)] DeviceFeeds? Feeds = null) : InstanceState;

    [GenerateSerializer, Immutable, Alias("reeve.pool.InstanceState.Failed")]
    public sealed record Failed([property: Id(0)] Fault Fault) : InstanceState;

    [GenerateSerializer, Immutable, Alias("reeve.pool.InstanceState.Stopping")]
    public sealed record Stopping : InstanceState;

    [GenerateSerializer, Immutable, Alias("reeve.pool.InstanceState.Stopped")]
    public sealed record Stopped : InstanceState;
}
