using System.Text.Json;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class PoolTypeForwardSender(IReplicaRequestRelay relay, PoolCalls calls) : IPoolTypeForward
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
            PoolBuild.Current, destination.PoolId, destination.PoolReplicaId, destination.PluginTypeId, operation, body,
            PoolForwardBudget.Carried(deadline), callId is null ? null : relay.Local, callId ?? Guid.Empty, run));
        if (relay.RequestSize(PoolTypeForwardWire.Kind, payload, processAddressed: true) > relay.MaxPayloadBytes)
            throw PoolTypeForwardFailures.RequestTooLarge(destination);

        var answer = PoolForwardBudget.Answer(deadline, relay.SendOverhead);
        var outcome = await relay.SendWithoutRosterAsync(
            destination.Host, PoolTypeForwardWire.Kind, payload, answer, PoolForwardBudget.Take(answer), cancellationToken).ConfigureAwait(false);
        try
        {
            return PoolForwardOutcomes.Result(
                outcome, code => PoolTypeForwardFailures.Of(code, destination), () => PoolTypeForwardFailures.Unconfirmed(destination));
        }
        catch (PoolCallException exception)
        {
            throw calls.Failures.Map(exception, destination.PoolId);
        }
    }
}
