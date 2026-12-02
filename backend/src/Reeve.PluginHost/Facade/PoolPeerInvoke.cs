using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolPeerInvoke(Guid ownerId, HostCalls calls) : IPeerPluginInvoke
{
    public IReadOnlyCollection<PeerPluginRef> GetPeers() =>
        calls.Blocking(
            HostTargets.PeersList,
            new InstanceRef(ownerId),
            PoolPluginJson.Default.InstanceRef,
            PoolPluginJson.Default.PeerListResponse).Peers;

    public async Task<string> InvokeAsync(string pluginTypeId, string payload, Guid? instanceId = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginTypeId);
        ArgumentNullException.ThrowIfNull(payload);
        var answer = await calls.CallAsync(
            HostTargets.PeersInvoke,
            new PeerInvokeRequest(ownerId, pluginTypeId, payload, instanceId, PoolPeerDepth.Current),
            PoolPluginJson.Default.PeerInvokeRequest,
            PoolPluginJson.Default.PeerInvokeResponse,
            ct).ConfigureAwait(false);
        return answer.Result;
    }
}
