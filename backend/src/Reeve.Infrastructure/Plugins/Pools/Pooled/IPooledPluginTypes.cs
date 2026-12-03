using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

public interface IPooledPluginTypes
{
    bool RunsInPool(string pluginTypeId);

    Task<IPluginFactory> ResolveAsync(string pluginTypeId, string assemblyPath, CancellationToken cancellationToken);

    Task<PluginPartsDescriptor> ResolvePartsAsync(string pluginTypeId, string assemblyPath, CancellationToken cancellationToken);
}
