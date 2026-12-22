using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledPluginFactories(
    IPooledTypeVerification verification,
    IPluginBuilds builds,
    IPoolAssignments assignments,
    PoolFailures failures,
    PooledBindings bindings,
    TimeProvider timeProvider,
    PoolEgressAccess egress,
    ILoggerFactory loggerFactory,
    IOptions<PluginsOptions> pluginsOptions,
    PooledCallBudgets budgets,
    PooledHandles handles,
    ViewerHomes viewerHomes)
{
    public PooledPluginFactory Create(NativePluginEntry entry) =>
        Create(entry.PluginTypeId, entry.Version, new PluginBuildRef.InDirectory(entry.AssemblyPath), entry.Declared);

    public PooledPluginFactory Create(string pluginTypeId, string? version, PluginBuildRef build, PluginDeclaration declared) =>
        new(
            pluginTypeId,
            version,
            build,
            declared,
            verification,
            builds,
            assignments,
            failures,
            bindings,
            timeProvider,
            egress,
            loggerFactory,
            TimeSpan.FromSeconds(pluginsOptions.Value.Diagnostics.CollectTimeoutSeconds),
            budgets,
            handles,
            pluginsOptions.Value.CacheMaxEntries,
            viewerHomes);
}
