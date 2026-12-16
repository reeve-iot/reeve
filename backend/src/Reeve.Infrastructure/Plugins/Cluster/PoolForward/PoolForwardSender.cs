using System.Text.Json;
using Reeve.Application.Abstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class PoolForwardSender(IOwnerRouter router) : IPoolForward
{
    public async Task<JsonElement> ForwardAsync(
        PoolForwardDestination destination, string target, JsonElement body, TimeSpan deadline, CancellationToken cancellationToken)
    {
        if (deadline <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(deadline), "A forwarded call needs a deadline that is positive and finite.");

        var payload = PoolForwardWire.WriteRequest(new PoolForwardRequest(
            PoolBuild.Current, destination.PoolId, destination.PoolReplicaId, destination.InstanceId, destination.Incarnation,
            target, body, PoolForwardBudget.Carried(deadline)));
        var outcome = await router.AskOwnerAsync(
            PoolHostKey.Of(destination.PoolId),
            PoolForwardWire.Kind,
            payload,
            PoolForwardBudget.Of(deadline, router.SendOverhead),
            cancellationToken).ConfigureAwait(false);
        return PoolForwardOutcomes.Result(
            outcome,
            code => PoolForwardFailures.Of(code, destination),
            reason => PoolForwardFailures.NotRun(reason, destination),
            () => PoolForwardFailures.Unconfirmed(destination));
    }
}
