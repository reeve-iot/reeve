using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Files;

internal sealed class RecordingPooledTypes(IPooledPluginTypes inner, TypePaths paths) : IPooledPluginTypes
{
    public PooledTypeSelection FactoryAt(string pluginTypeId, string assemblyPath)
    {
        paths.Add(pluginTypeId, assemblyPath);
        return inner.FactoryAt(pluginTypeId, assemblyPath);
    }
}
