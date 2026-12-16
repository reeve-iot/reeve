using System.Text.Json;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class PoolTypeForwardSender(IOwnerRouter router, IReplicaRequestRelay relay, PoolCalls calls) : IPoolTypeForward
{
    public async Task<JsonElement> ForwardAsync(
        PoolTypeForwardDestination destination,
        string operation,
        JsonElement body,
        TimeSpan deadline,
        Guid? callId,
        PoolTypeForwardRun? run,
        CancellationToken cancellationToken)
    {
        if (deadline <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(deadline), "A forwarded call needs a deadline that is positive and finite.");

        var payload = PoolTypeForwardWire.WriteRequest(new PoolTypeForwardRequest(
            PoolBuild.Current, destination.PoolId, Guid.Empty, destination.PluginTypeId, operation, body,
            PoolForwardBudget.Carried(deadline), callId is null ? null : relay.Local, callId ?? Guid.Empty, run));
        var outcome = await router.AskOwnerAsync(
            PoolHostKey.Of(destination.PoolId),
            PoolTypeForwardWire.Kind,
            payload,
            PoolForwardBudget.Of(deadline, router.SendOverhead),
            cancellationToken).ConfigureAwait(false);
        try
        {
            return PoolForwardOutcomes.Result(
                outcome,
                code => PoolTypeForwardFailures.Of(code, destination),
                reason => PoolTypeForwardFailures.NotRun(reason, destination),
                () => PoolTypeForwardFailures.Unconfirmed(destination));
        }
        catch (PoolCallException exception)
        {
            throw calls.Failures.Map(exception, destination.PoolId);
        }
    }
}
