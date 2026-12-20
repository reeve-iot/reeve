using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Instances;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolOutputLocators(IPoolObservations observations, IInstanceCalls calls)
{
    public IOutputPluginLocator For(PoolInstanceHost instances, string pluginTypeId) =>
        new PoolWideOutputPluginLocator(new PoolOutputPluginLocator(instances, pluginTypeId), pluginTypeId, observations, calls);
}
