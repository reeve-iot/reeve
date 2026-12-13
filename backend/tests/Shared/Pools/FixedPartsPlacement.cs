using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Tests.Shared;

internal sealed class FixedPartsPlacement : IPooledPartsPlacement
{
    private readonly List<PooledPartsType> types = [];
    private readonly List<(string PoolId, string PluginTypeId)> verified = [];

    public IReadOnlyList<(string PoolId, string PluginTypeId)> Verified => verified;

    public FixedPartsPlacement Declaring(string pluginTypeId, string? version = null)
    {
        types.Add(new PooledPartsType(pluginTypeId, version));
        return this;
    }

    public IReadOnlyList<PooledPartsType> Types() => [.. types];

    public Task VerifyInAsync(PoolReplica replica, string pluginTypeId, CancellationToken cancellationToken)
    {
        verified.Add((replica.PoolId, pluginTypeId));
        return Task.CompletedTask;
    }
}
