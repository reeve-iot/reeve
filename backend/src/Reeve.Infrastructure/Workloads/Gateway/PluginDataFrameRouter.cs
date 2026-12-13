using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed class PluginDataFrameRouter(IPluginInstanceManager pluginInstanceManager, Func<IPoolHostRefusals> refusals) : IPluginDataFrameRouter
{
    public IAdapterTelemetryIngestor? ResolveIngestor(Guid pluginInstanceId)
        => PluginCapabilities.Of<IAdapterTelemetryIngestor>(pluginInstanceManager.GetLoadedOrRemotePlugin(pluginInstanceId));

    public bool IsInstanceLoaded(Guid pluginInstanceId)
        => pluginInstanceManager.GetLoadedOrRemotePlugin(pluginInstanceId) is not null;

    public IAdapterDataFrameIngestor? ResolveDataFrameIngestor(Guid pluginInstanceId)
        => PluginCapabilities.Of<IAdapterDataFrameIngestor>(pluginInstanceManager.GetLoadedOrRemotePlugin(pluginInstanceId));

    public IAdapterObservationConsumer? ResolveObservationConsumer(Guid pluginInstanceId)
        => PluginCapabilities.Of<IAdapterObservationConsumer>(pluginInstanceManager.GetLoadedPlugin(pluginInstanceId));

    public PluginIncarnation? ResolvePluginIncarnation(Guid pluginInstanceId) =>
        pluginInstanceManager.GetPluginIncarnation(pluginInstanceId);

    public bool IsSingleCopy(Guid pluginInstanceId) => pluginInstanceManager.IsSingleCopy(pluginInstanceId);

    public async ValueTask<string?> UnreachableAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        if (pluginInstanceManager.GetLoadedPlugin(pluginInstanceId) is not null || pluginInstanceManager.GetLoadedOrRemotePlugin(pluginInstanceId) is not null)
        {
            return null;
        }

        var refusal = await refusals().ForInstanceAsync(pluginInstanceId, null, cancellationToken).ConfigureAwait(false);
        return refusal is { NamesOtherHost: false } ? refusal.Message : null;
    }

    public string? GetPluginVersion(Guid pluginInstanceId)
    {
        if (pluginInstanceManager.GetLoadedPlugin(pluginInstanceId) is not { } plugin) return null;
        return plugin is IPluginVersionFact fact ? fact.PluginVersion : PluginAssemblyVersion.Of(plugin.GetType().Assembly);
    }
}
