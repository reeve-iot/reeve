namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPoolHostRule
{
    bool SingleCopy(string poolId);

    bool Holds(string poolId);

    string? PoolOf(string pluginTypeId);

    bool SingleCopyFor(string pluginTypeId) => PoolOf(pluginTypeId) is { } pool && SingleCopy(pool);

    string? HeldPoolOf(string pluginTypeId) => PoolOf(pluginTypeId) is { } pool && Holds(pool) ? pool : null;

    bool HoldsFor(string pluginTypeId) => HeldPoolOf(pluginTypeId) is not null;
}
