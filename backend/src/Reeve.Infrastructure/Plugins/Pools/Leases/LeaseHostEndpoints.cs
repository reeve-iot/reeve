using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools.Leases;

internal sealed class LeaseHostEndpoints(HostEndpoints endpoints, PooledLeases leases) : IPoolHostEndpoints
{
    public void Register(IPoolHandlers session, PoolReplicaId replicaId)
    {
        var json = PoolLeaseJson.Default;
        var empty = PoolProtocolJson.Default.PoolEmpty;

        endpoints.Handle(session, replicaId, LeaseTargets.Acquire, json.LeaseAcquireRequest, json.LeaseAcquireResponse, request => request.InstanceId,
            (binding, request, cancellationToken) => leases.AcquireAsync(binding, request.ResourceId, cancellationToken),
            BindingKinds.Instance);
        endpoints.Handle(session, replicaId, LeaseTargets.Check, json.LeaseCheckRequest, json.LeaseCheckResponse, request => request.InstanceId,
            (binding, request, _) => Task.FromResult(leases.Check(binding, request.LeaseIds)),
            BindingKinds.Instance);
        endpoints.Handle(session, replicaId, LeaseTargets.Release, json.LeaseReleaseRequest, empty, request => request.InstanceId,
            async (binding, request, _) =>
            {
                await leases.ReleaseAsync(binding, request.LeaseId).ConfigureAwait(false);
                return new PoolEmpty();
            },
            BindingKinds.Instance);
    }
}
