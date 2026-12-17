using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools.Leases;

internal sealed class HolderHostEndpoints(HostEndpoints endpoints) : IPoolHostEndpoints
{
    public void Register(IPoolHandlers session, PoolReplicaId replicaId)
    {
        var json = PoolLeaseJson.Default;
        var empty = PoolProtocolJson.Default.PoolEmpty;

        endpoints.Handle(session, replicaId, LeaseTargets.HolderTypedCommand, json.HolderTypedCommandRequest, empty, request => request.InstanceId,
            async (binding, request, cancellationToken) =>
            {
                await HostEndpoints.Facade<IPluginConnectionOwnership>(binding)
                    .SendDeviceCommandToHolderAsync(request.ResourceId, request.DeviceSourceId, request.Command, cancellationToken)
                    .ConfigureAwait(false);
                return new PoolEmpty();
            },
            BindingKinds.Instance,
            HolderCallFaults.ToCallException);
        endpoints.Handle(session, replicaId, LeaseTargets.HolderCommand, json.HolderRawCommandRequest, empty, request => request.InstanceId,
            async (binding, request, cancellationToken) =>
            {
                await HostEndpoints.Facade<IPluginConnectionOwnership>(binding)
                    .SendDeviceCommandToHolderAsync(request.ResourceId, request.DeviceSourceId, request.CommandName, request.PayloadJson, cancellationToken)
                    .ConfigureAwait(false);
                return new PoolEmpty();
            },
            BindingKinds.Instance,
            HolderCallFaults.ToCallException);
        endpoints.Handle(session, replicaId, LeaseTargets.HolderResync, json.HolderResyncRequest, empty, request => request.InstanceId,
            async (binding, request, cancellationToken) =>
            {
                await HostEndpoints.Facade<IPluginConnectionOwnership>(binding)
                    .TriggerResyncOnHolderAsync(request.ResourceId, cancellationToken)
                    .ConfigureAwait(false);
                return new PoolEmpty();
            },
            BindingKinds.Instance,
            HolderCallFaults.ToCallException);
    }
}
