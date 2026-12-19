using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class InstanceOnlyProbeEndpoints(HostEndpoints endpoints) : IPoolHostEndpoints
{
    public void Register(IPoolHandlers session, PoolReplicaId replicaId) =>
        endpoints.Handle(
            session,
            replicaId,
            ScopeRig.InstanceOnlyTarget,
            PoolPluginJson.Default.InstanceRef,
            PoolProtocolJson.Default.PoolEmpty,
            request => request.InstanceId,
            (_, _, _) => Task.FromResult(new PoolEmpty()),
            BindingKinds.Instance);
}
