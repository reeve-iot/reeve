using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.Plugins;

internal interface IEnabledPlugins
{
    Task<bool> AreReadyAsync(bool withAdapters, CancellationToken cancellationToken);
}

internal sealed class EnabledPlugins(
    IConfigView<PluginConfig> config, IPluginInstanceManager instances, SessionLossReader adapters) : IEnabledPlugins
{
    public async Task<bool> AreReadyAsync(bool withAdapters, CancellationToken cancellationToken)
    {
        if (config.TryGet() is not { } current)
        {
            return false;
        }

        var enabled = current.Instances.Rows
            .Where(row => row.Value.IsEnabled && !PlatformOwnedPluginInstance.IsPlatformOwned(row.Value.PluginTypeId))
            .Select(row => row.Key)
            .ToArray();
        return enabled.All(instances.IsInstanceRunning)
            && (!withAdapters || await adapters.ReadLostAsync(enabled, cancellationToken).ConfigureAwait(false)
                is { DeploymentsLoaded: true, Lost.Count: 0 });
    }
}
