using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPoolHostEndpoints
{
    void Register(PoolSession session, PoolReplicaId replicaId);
}
