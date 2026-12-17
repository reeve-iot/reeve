using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable]
public abstract record InstanceState
{
    private protected InstanceState()
    {
    }

    [GenerateSerializer, Immutable]
    public sealed record Starting : InstanceState;

    [GenerateSerializer, Immutable]
    public sealed record Running : InstanceState;

    [GenerateSerializer, Immutable]
    public sealed record Failed([property: Id(0)] string Reason) : InstanceState;

    [GenerateSerializer, Immutable]
    public sealed record Stopping : InstanceState;

    [GenerateSerializer, Immutable]
    public sealed record Stopped : InstanceState;
}
