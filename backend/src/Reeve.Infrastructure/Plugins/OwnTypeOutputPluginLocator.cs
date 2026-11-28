using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal interface IOutputPluginsByType
{
    IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPluginsOf(string pluginTypeId);
}

internal sealed class OwnTypeOutputPluginLocator(IOutputPluginsByType running, string pluginTypeId) : IOutputPluginLocator
{
    public IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPlugins() =>
        running.GetOutputPluginsOf(pluginTypeId);
}
