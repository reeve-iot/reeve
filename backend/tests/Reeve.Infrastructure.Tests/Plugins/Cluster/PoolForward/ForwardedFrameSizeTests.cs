using System.Text;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class ForwardedFrameSizeTests
{
    private const int InboundMessageLimit = 1024 * 1024;

    private static async Task<bool> ForwardsAsync(IAdapterDataFrameIngestor ingestor, string payloadJson)
    {
        try
        {
            await ingestor.IngestAdapterDataFrameAsync("vendor.frame", payloadJson);
            return true;
        }
        catch (PooledPluginCallException exception) when (exception.Code == PoolForwardCodes.TooLarge)
        {
            return false;
        }
    }

    private static async Task<int> LargestForwardedAsync(Func<int, string> payloadOfLength)
    {
        var rig = new RemotePluginRig(InstanceContracts.AdapterDataFrames);
        rig.Forward.PoolAnswers("{}");
        var ingestor = rig.Plugin.TryGetCapability<IAdapterDataFrameIngestor>()!;
        var low = 0;
        var high = InboundMessageLimit;
        while (low < high)
        {
            var middle = low + ((high - low + 1) / 2);
            if (await ForwardsAsync(ingestor, payloadOfLength(middle)))
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        return low;
    }

    private static string PlainText(int length) => "\"" + new string('x', length - 2) + "\"";

    private static string QuoteDense(int length)
    {
        var builder = new StringBuilder("[", length);
        while (builder.Length + 4 < length)
        {
            builder.Append("\"a\",");
        }

        return builder.Append("\"a\"]").ToString();
    }

    [Fact]
    public async Task A_plain_text_frame_forwards_up_to_a_few_hundred_bytes_below_the_inbound_message_limit()
    {
        var largest = await LargestForwardedAsync(PlainText);

        largest.Should().BeInRange(InboundMessageLimit - 1024, InboundMessageLimit - 1);
    }

    [Fact]
    public async Task A_frame_dense_in_quotation_marks_forwards_far_less_than_the_same_frame_at_the_host()
    {
        var largest = await LargestForwardedAsync(QuoteDense);

        largest.Should().BeInRange(InboundMessageLimit * 35 / 100, InboundMessageLimit * 45 / 100);
    }
}
