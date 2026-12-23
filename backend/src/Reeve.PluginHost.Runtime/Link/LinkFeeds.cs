using System.Globalization;
using Reeve.PluginHost.Feeds;

namespace Reeve.PluginHost.Link;

internal static class LinkFeeds
{
    private const string Instance = "instance";
    private const string Channel = "channel";
    private const string Sender = "sender";
    private const string Sequence = "sequence";

    public static void PostFeed(this FrameLink link, Guid instanceId, FeedFrame frame) =>
        link.Post(LinkTargets.Feed, frame.Payload, new Dictionary<string, string>
        {
            [Instance] = instanceId.ToString("N"),
            [Channel] = frame.Channel.ToString(),
            [Sender] = frame.Sender.ToString("N"),
            [Sequence] = frame.Sequence.ToString(CultureInfo.InvariantCulture),
        });

    public static (Guid InstanceId, FeedFrame Frame) Read(IReadOnlyDictionary<string, string> meta, ReadOnlyMemory<byte> payload) =>
        (Guid.Parse(meta[Instance]), new FeedFrame(Enum.Parse<PoolFeedChannel>(meta[Channel]), payload, Guid.Parse(meta[Sender]), long.Parse(meta[Sequence], CultureInfo.InvariantCulture)));
}
