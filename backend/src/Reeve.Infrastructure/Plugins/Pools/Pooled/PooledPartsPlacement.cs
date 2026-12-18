using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Plugins.Pools.Egress;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledPartsPlacement(
    PooledPartsRegistrar registrar,
    IPooledTypeVerification verification,
    PluginAssemblyHashes hashes,
    PoolEgressAccess egress) : IPooledPartsPlacement
{
    public IReadOnlyList<PooledPartsType> Types() =>
        [.. registrar.Owners().Select(owner => new PooledPartsType(owner.PluginTypeId, owner.Version))];

    public async Task VerifyInAsync(PoolReplica replica, string pluginTypeId, CancellationToken cancellationToken)
    {
        var owner = registrar.CurrentOf(pluginTypeId)
            ?? throw new InvalidOperationException($"The plugin type '{pluginTypeId}' declares no parts in this process.");
        await PooledPlugin.VerifyTypeInAsync(
            replica, verification, hashes, owner.PluginTypeId, owner.Version, owner.AssemblyPath, owner.Declared, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<bool> WouldRefuseForMissingProxyAddressAsync(string pluginTypeId, string poolId, CancellationToken cancellationToken) =>
        egress.WouldRefuseStartAsync(pluginTypeId, registrar.CurrentOf(pluginTypeId)?.RequestedFallback, poolId, cancellationToken);
}
