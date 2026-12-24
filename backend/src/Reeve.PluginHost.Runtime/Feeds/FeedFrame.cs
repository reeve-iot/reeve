namespace Reeve.PluginHost.Feeds;

internal enum PoolFeedChannel
{
    State,
    Typed,
}

internal sealed record FeedFrame(PoolFeedChannel Channel, ReadOnlyMemory<byte> Payload, Guid Sender, long Sequence);
