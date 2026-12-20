using Orleans;

namespace Reeve.PluginHost.Grains;

[GenerateSerializer, Alias("reeve.pool.FeedChannel")]
public enum FeedChannel
{
    State,
    Typed,
}

[GenerateSerializer, Immutable, Alias("reeve.pool.FeedDelivery")]
public sealed record FeedDelivery(
    [property: Id(0)] FeedChannel Channel,
    [property: Id(1)] ReadOnlyMemory<byte> Payload,
    [property: Id(2)] Guid Sender,
    [property: Id(3)] long Sequence);
