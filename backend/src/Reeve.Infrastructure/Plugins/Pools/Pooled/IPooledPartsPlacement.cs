namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public interface IPooledPartsPlacement
{
    IReadOnlyList<PooledPartsType> Types();

    Task VerifyInAsync(PoolReplica replica, string pluginTypeId, CancellationToken cancellationToken);

    Task<bool> WouldRefuseForMissingProxyAddressAsync(string pluginTypeId, string poolId, CancellationToken cancellationToken);
}

public sealed record PooledPartsType(string PluginTypeId, string? Version);
