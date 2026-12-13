using System.Text.Json;
using Reeve.Application.Abstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class PoolForwardSender(IReplicaRequestRelay relay) : IPoolForward
{
    public async Task<JsonElement> ForwardAsync(
        PoolForwardDestination destination, string target, JsonElement body, TimeSpan deadline, CancellationToken cancellationToken)
    {
        if (deadline <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(deadline), "A forwarded call needs a deadline that is positive and finite.");

        var payload = PoolForwardWire.WriteRequest(new PoolForwardRequest(
            PoolBuild.Current, destination.PoolId, destination.PoolReplicaId, destination.InstanceId, destination.Incarnation,
            target, body, PoolForwardBudget.Carried(deadline)));
        if (relay.RequestSize(PoolForwardWire.Kind, payload, processAddressed: true) > relay.MaxPayloadBytes)
            throw PoolForwardFailures.Of(PoolForwardCodes.TooLarge, destination);

        var answer = PoolForwardBudget.Answer(deadline, relay.SendOverhead);
        var outcome = await relay.SendWithoutRosterAsync(
            destination.Host, PoolForwardWire.Kind, payload, answer, PoolForwardBudget.Take(answer), cancellationToken).ConfigureAwait(false);
        return PoolForwardOutcomes.Result(
            outcome, code => PoolForwardFailures.Of(code, destination), () => PoolForwardFailures.Unconfirmed(destination));
    }
}
