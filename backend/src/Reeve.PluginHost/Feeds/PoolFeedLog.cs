using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Feeds;

internal static partial class PoolFeedLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "A {Kind} state handler of the instance {InstanceId} failed on the subscription {SubscriptionId}.")]
    public static partial void HandlerFailed(ILogger logger, Exception exception, FeedKind kind, Guid instanceId, Guid subscriptionId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A {Kind} state handler of the instance {InstanceId} was cancelled on the subscription {SubscriptionId}.")]
    public static partial void HandlerCancelled(ILogger logger, FeedKind kind, Guid instanceId, Guid subscriptionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cancelling a {Kind} state handler of the instance {InstanceId} failed.")]
    public static partial void CancelFailed(ILogger logger, Exception exception, FeedKind kind, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Ending the {Kind} subscription {SubscriptionId} of the instance {InstanceId} in the host failed.")]
    public static partial void UnsubscribeFailed(ILogger logger, Exception exception, FeedKind kind, Guid subscriptionId, Guid instanceId);
}
