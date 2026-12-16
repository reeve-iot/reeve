using System.Text.Json;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledAlertForwarding(IPoolHostRule rule, Func<IRemotePlugins> remote, Func<IPoolTypeForward> forward)
{
    public PoolTypeForwardDestination? DestinationOf(string pluginTypeId, string poolId) =>
        rule.Holds(poolId) && remote().HostOf(poolId) is { } host
            ? new PoolTypeForwardDestination(host.Host, poolId, host.PoolReplicaId, pluginTypeId)
            : null;

    public async Task<string> DeliverAsync(
        PoolTypeForwardDestination destination, string subscriberName, RepairsIssueRaisedEvent alert, CancellationToken cancellationToken)
    {
        var body = PoolTypeForwardWire.WriteAlertRequest(new PoolTypeAlertRequest(
            subscriberName,
            JsonSerializer.SerializeToElement(new AlertDeliveryRequest(alert), PoolPluginJson.Default.AlertDeliveryRequest)));
        var answer = await forward().ForwardAsync(
            destination, PoolTypeForwardOperations.AlertDeliver, body, PooledAlertSubscriber.DeliveryBound, callId: null, run: null, cancellationToken).ConfigureAwait(false);
        return PoolTypeForwardWire.ReadAlertAnswer(answer).Outcome;
    }
}
