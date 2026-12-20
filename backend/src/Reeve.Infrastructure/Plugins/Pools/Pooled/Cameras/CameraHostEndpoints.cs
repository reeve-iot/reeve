using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;

internal sealed class CameraHostEndpoints(HostEndpoints endpoints, PooledHandles handles) : IPoolHostEndpoints
{
    public void Register(IPoolHandlers handlers, PoolReplicaId replicaId) =>
        endpoints.Handle(
            handlers,
            replicaId,
            CameraHostTargets.Signal,
            PoolPluginJson.Default.CameraSignalRequest,
            PoolProtocolJson.Default.PoolEmpty,
            request => request.InstanceId,
            SignalAsync,
            BindingKinds.Instance | BindingKinds.Viewer);

    private Task<PoolEmpty> SignalAsync(PooledBinding binding, CameraSignalRequest request, CancellationToken cancellationToken)
    {
        using var use = handles.Use<PooledSignalSink>(binding, request.SessionId);
        use.Resource.Offer(CameraWireMapping.ToSdk(request.Signal));
        return Task.FromResult(new PoolEmpty());
    }
}
