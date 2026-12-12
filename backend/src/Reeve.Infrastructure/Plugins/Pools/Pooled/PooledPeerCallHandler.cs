using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledPeerCallHandler(IPooledInstance owner) : IPeerCallHandler
{
    public bool ExposesPeerCalls => true;

    public async Task<string> HandlePeerCallAsync(PeerCallContext caller, string payload, CancellationToken ct)
    {
        try
        {
            var answer = await owner.CallAsync(
                PeerTargets.Call,
                new PeerCallRequest(owner.InstanceId, caller.CallerPluginTypeId, caller.CallerInstanceId, payload, PeerCallDepth.Current),
                PoolPluginJson.Default.PeerCallRequest,
                PoolPluginJson.Default.PeerCallResponse,
                PoolDeadlines.Call,
                ct).ConfigureAwait(false);
            return answer.Result;
        }
        catch (PooledPluginCallException exception) when (exception.Code == HostFaultCodes.PeerFailed)
        {
            throw new PeerInvokeException(PoolCallLimits.CutMessage(exception.Message));
        }
    }
}
