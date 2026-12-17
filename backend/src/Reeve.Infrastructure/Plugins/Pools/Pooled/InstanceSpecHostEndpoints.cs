using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class InstanceSpecHostEndpoints(IInstanceSpecSource specs) : IPoolHostEndpoints
{
    public void Register(IPoolHandlers session, PoolReplicaId replicaId)
    {
        var json = PoolPluginJson.Default;
        session.Handle(
            HostInstanceTargets.Spec,
            json.InstanceSpecRequest,
            json.InstanceSpecResponse,
            (request, _, cancellationToken) => specs.AssembleAsync(request, replicaId, cancellationToken));
        session.Handle(
            HostInstanceTargets.Release,
            json.InstanceReleaseRequest,
            PoolProtocolJson.Default.PoolEmpty,
            async (request, _, _) =>
            {
                await specs.ReleaseAsync(request, replicaId).ConfigureAwait(false);
                return new PoolEmpty();
            });
    }
}
