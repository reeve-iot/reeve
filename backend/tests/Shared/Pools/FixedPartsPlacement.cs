using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Tests.Shared;

internal sealed class FixedPartsPlacement : IPooledPartsPlacement
{
    private readonly List<PooledPartsType> types = [];
    private readonly List<(string PoolId, string PluginTypeId)> verified = [];
    private PoolEgressAccess? egress;

    public IReadOnlyList<(string PoolId, string PluginTypeId)> Verified => verified;

    public FixedPartsPlacement Declaring(string pluginTypeId, string? version = null)
    {
        types.Add(new PooledPartsType(pluginTypeId, version));
        return this;
    }

    public FixedPartsPlacement WithEgress(PoolEgressAccess access)
    {
        egress = access;
        return this;
    }

    public IReadOnlyList<PooledPartsType> Types() => [.. types];

    public Task VerifyInAsync(PoolReplica replica, string pluginTypeId, CancellationToken cancellationToken)
    {
        verified.Add((replica.PoolId, pluginTypeId));
        return Task.CompletedTask;
    }

    public Task<bool> WouldRefuseForMissingProxyAddressAsync(string pluginTypeId, string poolId, CancellationToken cancellationToken) =>
        egress is null
            ? Task.FromResult(false)
            : egress.WouldRefuseStartAsync(pluginTypeId, new PluginManifestPermissions([], [], [], []), poolId, cancellationToken);
}
