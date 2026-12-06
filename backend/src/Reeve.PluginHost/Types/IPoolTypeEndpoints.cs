using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Types;

internal interface IPoolTypeEndpoints
{
    void Register(PoolSession session, PoolTypeHost types, PoolInstanceHost instances);
}
