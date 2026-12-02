using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal interface IPoolInstanceEndpoints
{
    void Register(PoolSession session, PoolInstanceHost instances);
}
