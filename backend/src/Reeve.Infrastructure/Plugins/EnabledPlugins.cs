using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins;

internal interface IEnabledPlugins
{
    bool AllRun { get; }
}

internal sealed class EnabledPlugins(IConfigView<PluginConfig> config, IPluginInstanceManager instances) : IEnabledPlugins
{
    public bool AllRun =>
        config.TryGet() is { } current
        && current.Instances.Rows.All(row =>
            !row.Value.IsEnabled || PlatformOwnedPluginInstance.IsPlatformOwned(row.Value.PluginTypeId) || instances.IsInstanceRunning(row.Key));
}
