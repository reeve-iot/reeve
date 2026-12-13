using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPoolHostRule
{
    bool SingleCopy(string poolId);

    bool Holds(string poolId);

    bool SingleCopyFor(IPluginFactory? factory) =>
        factory is PooledPluginFactory { AssignedPool: { } pool } && SingleCopy(pool);

    string? HeldPoolOf(IPluginFactory? factory) =>
        factory is PooledPluginFactory { AssignedPool: { } pool } && Holds(pool) ? pool : null;

    bool HoldsFor(IPluginFactory? factory) => HeldPoolOf(factory) is not null;
}
