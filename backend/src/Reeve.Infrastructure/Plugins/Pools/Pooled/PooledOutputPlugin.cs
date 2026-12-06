using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledOutputPlugin(PooledPlugin owner) : PooledPluginProxy(owner), IOutputPlugin;
