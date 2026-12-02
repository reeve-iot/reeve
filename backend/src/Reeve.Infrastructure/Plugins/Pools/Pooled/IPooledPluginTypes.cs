using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public interface IPooledPluginTypes
{
    bool RunsInPool(string pluginTypeId);

    Task<IPluginFactory> ResolveAsync(string pluginTypeId, string assemblyPath, CancellationToken cancellationToken);
}
