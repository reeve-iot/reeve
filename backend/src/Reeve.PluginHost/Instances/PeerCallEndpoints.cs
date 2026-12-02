using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Instances;

internal sealed class PeerCallEndpoints : IPoolInstanceEndpoints
{
    public void Register(PoolSession session, PoolInstanceHost instances) =>
        session.Handle(
            PluginTargets.PeerCall,
            PoolPluginJson.Default.PeerCallRequest,
            PoolPluginJson.Default.PeerCallResponse,
            (request, _, cancellationToken) => HandleAsync(instances, request, cancellationToken));

    private static async Task<PeerCallResponse> HandleAsync(PoolInstanceHost instances, PeerCallRequest request, CancellationToken cancellationToken)
    {
        var handler = instances.PeerHandlerOf(request.InstanceId);
        var caller = new PeerCallContext(request.CallerPluginTypeId, request.CallerInstanceId);
        var answer = await instances.InvokePluginAsync(
            request.InstanceId,
            async token =>
            {
                using var depth = PoolPeerDepth.Enter(request.Depth);
                try
                {
                    return new Answer(await handler.HandlePeerCallAsync(caller, request.Payload, token).ConfigureAwait(false), null);
                }
                catch (PeerInvokeException exception)
                {
                    return new Answer(null, exception.Message);
                }
            },
            cancellationToken).ConfigureAwait(false);
        return answer.Result is { } result
            ? new PeerCallResponse(result)
            : throw new PoolCallException(HostFaultCodes.PeerFailed, answer.PeerFailure ?? "The peer handler answered nothing.");
    }

    private sealed record Answer(string? Result, string? PeerFailure);
}
