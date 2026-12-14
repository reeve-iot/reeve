using System.Text.Json;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class ForwardedAlertDelivery(Func<IAlertSubscriberSlots> slots) : IPoolTypeOperation
{
    public string Name => PoolTypeForwardOperations.AlertDeliver;

    public Task<JsonElement> RunAsync(PoolTypeForwardRequest request, CancellationToken cancellationToken)
    {
        var forwarded = PoolTypeForwardWire.ReadAlertRequest(request.Body);
        var delivery = forwarded.Delivery.Deserialize(PoolPluginJson.Default.AlertDeliveryRequest)
            ?? throw new JsonException("A forwarded alert delivery carried no alert.");
        var outcome = slots().TryEnqueue(request.PluginTypeId, forwarded.SubscriberName, delivery.Alert) switch
        {
            AlertEnqueueResult.Queued => PoolTypeAlertOutcomes.Queued,
            AlertEnqueueResult.Full => PoolTypeAlertOutcomes.Full,
            _ => PoolTypeAlertOutcomes.NoSlot,
        };
        return Task.FromResult(PoolTypeForwardWire.WriteAlertAnswer(new PoolTypeAlertAnswer(outcome)));
    }
}
