using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable]
public abstract record InstanceHealth
{
    private protected InstanceHealth()
    {
    }

    [GenerateSerializer, Immutable]
    public sealed record Healthy : InstanceHealth;

    [GenerateSerializer, Immutable]
    public sealed record Degraded([property: Id(0)] string Reason) : InstanceHealth;

    [GenerateSerializer, Immutable]
    public sealed record Unhealthy([property: Id(0)] string Reason) : InstanceHealth;

    [GenerateSerializer, Immutable]
    public sealed record NotRunning : InstanceHealth;
}
