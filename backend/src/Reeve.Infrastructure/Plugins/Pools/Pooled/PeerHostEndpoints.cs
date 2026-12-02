using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PeerHostEndpoints(HostEndpoints endpoints) : IPoolHostEndpoints
{
    public const int MaxPluginTypeIdLength = 512;

    public void Register(PoolSession session, PoolReplicaId replicaId)
    {
        var json = PoolPluginJson.Default;

        endpoints.Handle(session, replicaId, HostTargets.PeersList, json.InstanceRef, json.PeerListResponse, request => request.InstanceId, ListAsync);
        endpoints.Handle(session, replicaId, HostTargets.PeersInvoke, json.PeerInvokeRequest, json.PeerInvokeResponse, request => request.InstanceId, InvokeAsync);
    }

    private static Task<PeerListResponse> ListAsync(PooledBinding binding, InstanceRef request, CancellationToken cancellationToken) =>
        Task.FromResult(new PeerListResponse(HostEndpoints.Facade<IPeerPluginInvoke>(binding).GetPeers().ToList()));

    private static async Task<PeerInvokeResponse> InvokeAsync(PooledBinding binding, PeerInvokeRequest request, CancellationToken cancellationToken)
    {
        if (request.Depth is < 0 or > PeerCallDepth.Max)
        {
            throw new PoolCallException(PoolCallCodes.MalformedRequest, $"The peer call depth must be between 0 and {PeerCallDepth.Max}.");
        }

        if (string.IsNullOrWhiteSpace(request.PluginTypeId) || request.PluginTypeId.Length > MaxPluginTypeIdLength)
        {
            throw new PoolCallException(PoolCallCodes.MalformedRequest, $"The peer plugin type id must hold between 1 and {MaxPluginTypeIdLength} characters.");
        }

        var peers = HostEndpoints.Facade<IPeerPluginInvoke>(binding);
        using var depth = PeerCallDepth.Enter(request.Depth);
        var result = await peers.InvokeAsync(request.PluginTypeId, request.Payload, request.TargetInstanceId, cancellationToken).ConfigureAwait(false);
        return new PeerInvokeResponse(result);
    }
}
