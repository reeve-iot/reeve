using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Feeds;

internal sealed class FeedInstanceEndpoints : IPoolInstanceEndpoints
{
    public void Register(PoolSession session, PoolInstanceHost instances)
    {
        var json = PoolFeedJson.Default;
        session.Handle(
            FeedTargets.State,
            json.StateDeliveryRequest,
            json.FeedDeliveryResponse,
            (request, _, cancellationToken) =>
            {
                var snapshot = ToSnapshot(request.Snapshot);
                return DeliverAsync(instances, request.InstanceId, (feeds, token) => feeds.DeliverAsync(request.SubscriptionId, snapshot, token), cancellationToken);
            });
        session.Handle(
            FeedTargets.Typed,
            json.TypedDeliveryRequest,
            json.FeedDeliveryResponse,
            (request, _, cancellationToken) =>
            {
                var snapshot = ToSnapshot(request.Snapshot);
                return DeliverAsync(instances, request.InstanceId, (feeds, token) => feeds.DeliverAsync(request.SubscriptionId, snapshot, token), cancellationToken);
            });
    }

    private static async Task<FeedDeliveryResponse> DeliverAsync(
        PoolInstanceHost instances,
        Guid instanceId,
        Func<PoolStateFeeds, CancellationToken, Task<bool>> deliver,
        CancellationToken cancellationToken)
    {
        if (instances.HostServicesOf(instanceId)?.TryGet<PoolStateFeeds>() is not { } feeds)
        {
            if (instances.IsCreating(instanceId))
            {
                throw new PoolCallException(PluginCallCodes.InstanceUnknown, $"The instance {instanceId:N} is still being created and cannot take a delivery yet.");
            }

            return new FeedDeliveryResponse(false);
        }

        try
        {
            var known = await instances.InvokePluginAsync(instanceId, token => deliver(feeds, token), cancellationToken).ConfigureAwait(false);
            return new FeedDeliveryResponse(known);
        }
        catch (PoolCallException exception) when (exception.Code == PluginCallCodes.InstanceUnknown)
        {
            return new FeedDeliveryResponse(false);
        }
    }

    private static DeviceStateSnapshot ToSnapshot(StateSnapshotWire wire) =>
        new(wire.LogicalDeviceId, wire.SourceId, wire.StateJson, wire.CapturedAtUtc, wire.SourceTimestampUtc)
        {
            CanonicalState = wire.CanonicalState,
        };

    private static TypedDeviceSnapshot ToSnapshot(TypedSnapshotWire wire) =>
        new(
            wire.LogicalDeviceId,
            wire.SourceId,
            wire.DeviceType,
            wire.Online,
            wire.Properties.ToDictionary(pair => pair.Key, pair => pair.Value),
            wire.CapturedAtUtc);
}
