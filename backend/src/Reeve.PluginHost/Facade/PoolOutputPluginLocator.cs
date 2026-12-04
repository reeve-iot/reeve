using Reeve.PluginAbstractions;
using Reeve.PluginHost.Instances;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolOutputPluginLocator(PoolInstanceHost instances, string pluginTypeId) : IOutputPluginLocator
{
    public IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPlugins()
    {
        var found = new List<(Guid InstanceId, IOutputPlugin Plugin)>();
        foreach (var slot in instances.SlotsSnapshot())
        {
            if (slot.TryLive() is { IsRunning: true, OutputPlugin: { } plugin } instance
                && string.Equals(instance.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase))
            {
                found.Add((slot.InstanceId, plugin));
            }
        }

        return found;
    }
}
