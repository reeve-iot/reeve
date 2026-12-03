using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Feeds;

internal sealed class FeedHostEndpoints(
    HostEndpoints endpoints,
    PooledHandles handles,
    IPoolReplicas replicas,
    TimeProvider timeProvider,
    ILogger<FeedHostEndpoints> logger) : IPoolHostEndpoints
{
    public void Register(PoolSession session, PoolReplicaId replicaId)
    {
        var json = PoolFeedJson.Default;
        var empty = PoolProtocolJson.Default.PoolEmpty;

        endpoints.Handle(session, replicaId, FeedTargets.Subscribe, json.FeedSubscribeRequest, empty, request => request.InstanceId, SubscribeAsync);
        endpoints.Handle(session, replicaId, FeedTargets.Unsubscribe, json.FeedUnsubscribeRequest, empty, request => request.InstanceId, UnsubscribeAsync);
    }

    private async Task<PoolEmpty> SubscribeAsync(PooledBinding binding, FeedSubscribeRequest request, CancellationToken cancellationToken)
    {
        if (request.Kind is not (FeedKind.State or FeedKind.Typed))
        {
            throw new PoolCallException(HostFaultCodes.ArgumentInvalid, "The feed kind is not known.");
        }

        var access = HostEndpoints.Facade<IDeviceReadAccess>(binding);
        var subscription = new PooledFeedSubscription(binding, request.SubscriptionId, request.Kind, access, replicas, handles, timeProvider, logger);
        handles.Open(
            binding,
            request.SubscriptionId,
            subscription,
            closeWhenIdle: false,
            new PooledHandleCap(
                PooledFeedLimits.MaxSubscriptionsPerInstance,
                FeedCodes.SubscriptionLimit,
                $"The instance holds {PooledFeedLimits.MaxSubscriptionsPerInstance} feed subscriptions, the most it may."));
        try
        {
            subscription.Start();
        }
        catch (ObjectDisposedException)
        {
            await handles.CloseAsync(binding, request.SubscriptionId).ConfigureAwait(false);
            throw new PoolCallException(PluginCallCodes.InstanceUnknown, "The instance's device feeds have ended.");
        }
        catch
        {
            await handles.CloseAsync(binding, request.SubscriptionId).ConfigureAwait(false);
            throw;
        }

        return new PoolEmpty();
    }

    private async Task<PoolEmpty> UnsubscribeAsync(PooledBinding binding, FeedUnsubscribeRequest request, CancellationToken cancellationToken)
    {
        await handles.CloseAsync(binding, request.SubscriptionId).ConfigureAwait(false);
        return new PoolEmpty();
    }
}
