using Reeve.PluginHost.Grains;

namespace Reeve.PluginHost.Feeds;

internal static class FeedDeliveries
{
    public static void Deliver(this PoolStateFeeds feeds, FeedDelivery delivery) => feeds.Deliver(FrameOf(delivery));

    public static FeedFrame FrameOf(FeedDelivery delivery) =>
        new(ChannelOf(delivery.Channel), delivery.Payload, delivery.Sender, delivery.Sequence);

    private static PoolFeedChannel ChannelOf(FeedChannel channel) => channel switch
    {
        FeedChannel.State => PoolFeedChannel.State,
        FeedChannel.Typed => PoolFeedChannel.Typed,
        _ => throw new InvalidOperationException($"The feed channel {channel} is not a known case."),
    };
}
