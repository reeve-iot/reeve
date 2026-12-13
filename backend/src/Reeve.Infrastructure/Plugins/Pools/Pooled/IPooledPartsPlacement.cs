namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public interface IPooledPartsPlacement
{
    IReadOnlyList<PooledPartsType> Types();

    Task VerifyInAsync(PoolReplica replica, string pluginTypeId, CancellationToken cancellationToken);
}

public sealed record PooledPartsType(string PluginTypeId, string? Version);
