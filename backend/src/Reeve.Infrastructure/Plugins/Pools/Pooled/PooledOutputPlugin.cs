using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledOutputPlugin(IPooledInstance owner) : PooledPluginProxy(owner), IOutputPlugin;
