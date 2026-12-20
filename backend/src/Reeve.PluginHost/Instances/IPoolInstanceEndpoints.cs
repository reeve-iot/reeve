using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal interface IPoolInstanceEndpoints
{
    void Register(IPoolHandlers handlers, PoolInstanceHost instances);
}
