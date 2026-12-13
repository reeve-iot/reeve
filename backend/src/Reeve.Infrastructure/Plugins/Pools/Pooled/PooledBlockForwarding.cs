using System.Text.Json;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledBlockForwarding(
    IPoolHostRule rule,
    Func<string, IPluginFactory?> factoryOf,
    Func<IRemotePlugins> remote,
    Func<IPoolTypeForward> forward,
    Func<PoolCallbackSessions> callbacks)
{
    public static readonly TimeSpan ForwardedBlockBudget = TimeSpan.FromMinutes(5);

    public PoolTypeForwardDestination? DestinationOf(string pluginTypeId) =>
        rule.HeldPoolOf(factoryOf(pluginTypeId)) is { } poolId && remote().HostOf(poolId) is { } host
            ? new PoolTypeForwardDestination(host.Host, poolId, host.PoolReplicaId, pluginTypeId)
            : null;

    public async Task<BlockExecuteResponse> ExecuteAsync(
        PoolTypeForwardDestination destination,
        BlockExecuteRequest request,
        Guid callId,
        IPooledBlockReveal? reveal,
        CancellationToken cancellationToken)
    {
        var held = reveal is null ? null : HoldReveal(destination, callId, reveal);
        try
        {
            var answer = await forward().ForwardAsync(
                destination,
                PoolTypeForwardOperations.BlockExecute,
                JsonSerializer.SerializeToElement(request, PoolPluginJson.Default.BlockExecuteRequest),
                ForwardedBlockBudget,
                callId,
                cancellationToken).ConfigureAwait(false);
            return answer.Deserialize(PoolPluginJson.Default.BlockExecuteResponse)
                ?? throw new JsonException("A forwarded block execute was answered with an empty response.");
        }
        finally
        {
            held?.Release(callId);
        }
    }

    private PoolCallbackSessions HoldReveal(PoolTypeForwardDestination destination, Guid callId, IPooledBlockReveal reveal)
    {
        var sessions = callbacks();
        sessions.Hold(
            callId,
            destination.Host.ProcessId,
            destination.PoolId,
            new RevealCallbackReceiver(reveal, sessions.AnswerFits),
            PoolCallbackBudget.RevealCallbackBudget);
        return sessions;
    }
}
