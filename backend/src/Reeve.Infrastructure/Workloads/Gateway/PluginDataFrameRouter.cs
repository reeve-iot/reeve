using System.Reflection;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed class PluginDataFrameRouter(IPluginInstanceManager pluginInstanceManager) : IPluginDataFrameRouter
{
    public IAdapterTelemetryIngestor? ResolveIngestor(Guid pluginInstanceId)
        => PluginCapabilities.Of<IAdapterTelemetryIngestor>(pluginInstanceManager.GetLoadedPlugin(pluginInstanceId));

    public bool IsInstanceLoaded(Guid pluginInstanceId)
        => pluginInstanceManager.GetLoadedPlugin(pluginInstanceId) is not null;

    public IAdapterDataFrameIngestor? ResolveDataFrameIngestor(Guid pluginInstanceId)
        => PluginCapabilities.Of<IAdapterDataFrameIngestor>(pluginInstanceManager.GetLoadedPlugin(pluginInstanceId));

    public IAdapterObservationConsumer? ResolveObservationConsumer(Guid pluginInstanceId)
        => PluginCapabilities.Of<IAdapterObservationConsumer>(pluginInstanceManager.GetLoadedPlugin(pluginInstanceId));

    public PluginIncarnation? ResolvePluginIncarnation(Guid pluginInstanceId) =>
        pluginInstanceManager.GetPluginIncarnation(pluginInstanceId);

    public string? GetPluginVersion(Guid pluginInstanceId)
    {
        if (pluginInstanceManager.GetLoadedPlugin(pluginInstanceId) is not { } plugin) return null;
        var assembly = plugin.GetType().Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
               ?? assembly.GetName().Version?.ToString();
    }
}
