using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Feeds;

internal sealed class FeedHostEndpoints(
    HostEndpoints endpoints,
    PooledHandles handles,
    PoolCalls calls,
    TimeProvider timeProvider,
    ILogger<FeedHostEndpoints> logger) : IPoolHostEndpoints
{
    public void Register(IPoolHandlers session, PoolReplicaId replicaId)
    {
        var json = PoolFeedJson.Default;
        var empty = PoolProtocolJson.Default.PoolEmpty;

        endpoints.Handle(session, replicaId, FeedTargets.Subscribe, json.FeedSubscribeRequest, empty, request => request.InstanceId, SubscribeAsync, BindingKinds.Instance);
        endpoints.Handle(session, replicaId, FeedTargets.Unsubscribe, json.FeedUnsubscribeRequest, empty, request => request.InstanceId, UnsubscribeAsync, BindingKinds.Instance);
    }

    private async Task<PoolEmpty> SubscribeAsync(PooledBinding binding, FeedSubscribeRequest request, CancellationToken cancellationToken)
    {
        var access = HostEndpoints.Facade<IDeviceReadAccess>(binding);
        var subscription = new PooledFeedSubscription(binding, request.SubscriptionId, request.Kind, access, calls, handles, timeProvider, logger);
        handles.Open(
            binding,
            request.SubscriptionId,
            subscription,
            closeWhenIdle: false,
            new PooledHandleCap(HostLimitResources.Subscriptions, PooledFeedLimits.MaxSubscriptionsPerInstance));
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
