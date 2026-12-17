using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Immutable, Alias("reeve.pool.InstanceOperation")]
public abstract record InstanceOperation
{
    private protected InstanceOperation()
    {
    }

    [GenerateSerializer, Immutable, Alias("reeve.pool.InstanceOperation.Stop")]
    public sealed record Stop : InstanceOperation;

    [GenerateSerializer, Immutable, Alias("reeve.pool.InstanceOperation.Start")]
    public sealed record Start : InstanceOperation;

    [GenerateSerializer, Immutable, Alias("reeve.pool.InstanceOperation.Reload")]
    public sealed record Reload : InstanceOperation;
}
