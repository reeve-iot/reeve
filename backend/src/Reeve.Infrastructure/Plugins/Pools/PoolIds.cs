using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins.Pools;

public static class PoolIds
{
    public const string Default = PluginPool.ReservedId;

    public static bool ConnectsFromOutside(string poolId) => !string.Equals(poolId, Default, StringComparison.Ordinal);
}
