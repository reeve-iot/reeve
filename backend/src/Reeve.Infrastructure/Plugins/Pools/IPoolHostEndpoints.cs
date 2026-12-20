using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPoolHostEndpoints
{
    void Register(IPoolHandlers handlers, PoolReplicaId replicaId);
}
