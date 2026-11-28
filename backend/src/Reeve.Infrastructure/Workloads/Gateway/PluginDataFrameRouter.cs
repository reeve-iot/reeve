using System.Reflection;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway;

public sealed class PluginDataFrameRouter(IPluginInstanceManager pluginInstanceManager) : IPluginDataFrameRouter
{
    public IAdapterTelemetryIngestor? ResolveIngestor(Guid pluginInstanceId)
        => pluginInstanceManager.GetLoadedPlugin(pluginInstanceId) as IAdapterTelemetryIngestor;

    public bool IsInstanceLoaded(Guid pluginInstanceId)
        => pluginInstanceManager.GetLoadedPlugin(pluginInstanceId) is not null;

    public IAdapterDataFrameIngestor? ResolveDataFrameIngestor(Guid pluginInstanceId)
        => pluginInstanceManager.GetLoadedPlugin(pluginInstanceId) as IAdapterDataFrameIngestor;

    public IAdapterObservationConsumer? ResolveObservationConsumer(Guid pluginInstanceId)
        => pluginInstanceManager.GetLoadedPlugin(pluginInstanceId) as IAdapterObservationConsumer;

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
