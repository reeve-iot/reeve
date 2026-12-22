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

    public async Task VerifyInAsync(string poolId, string pluginTypeId, CancellationToken cancellationToken)
    {
        var owner = registrar.CurrentOf(pluginTypeId)
            ?? throw new InvalidOperationException($"The plugin type '{pluginTypeId}' declares no parts in this process.");
        var assemblySha256 = await hashes.OfAsync(owner.AssemblyPath, cancellationToken).ConfigureAwait(false);
        await verification.EnsureAsync(
            poolId, new PooledTypeSource(owner.PluginTypeId, owner.Version, new Builds.PluginBuildRef.InDirectory(owner.AssemblyPath), assemblySha256, owner.Declared), cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<bool> WouldRefuseForMissingProxyAddressAsync(string pluginTypeId, string poolId, CancellationToken cancellationToken) =>
        egress.WouldRefuseStartAsync(pluginTypeId, registrar.CurrentOf(pluginTypeId)?.RequestedFallback, poolId, cancellationToken);
}
