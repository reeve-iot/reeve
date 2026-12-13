using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPoolHostRule
{
    bool Holds(string poolId);

    string? HeldPoolOf(IPluginFactory? factory) =>
        factory is PooledPluginFactory pooled && Holds(pooled.AssignedPool) ? pooled.AssignedPool : null;

    bool HoldsFor(IPluginFactory? factory) => HeldPoolOf(factory) is not null;
}
