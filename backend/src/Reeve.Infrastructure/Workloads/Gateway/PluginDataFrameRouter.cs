using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed class PluginDataFrameRouter(IPluginInstanceManager pluginInstanceManager) : IPluginDataFrameRouter
{
    public IAdapterTelemetryIngestor? ResolveIngestor(Guid pluginInstanceId)
        => PluginCapabilities.Of<IAdapterTelemetryIngestor>(pluginInstanceManager.GetLoadedOrRemotePlugin(pluginInstanceId));

    public bool IsInstanceLoaded(Guid pluginInstanceId)
        => pluginInstanceManager.GetLoadedOrRemotePlugin(pluginInstanceId) is not null;

    public IAdapterDataFrameIngestor? ResolveDataFrameIngestor(Guid pluginInstanceId)
        => PluginCapabilities.Of<IAdapterDataFrameIngestor>(pluginInstanceManager.GetLoadedOrRemotePlugin(pluginInstanceId));
}
