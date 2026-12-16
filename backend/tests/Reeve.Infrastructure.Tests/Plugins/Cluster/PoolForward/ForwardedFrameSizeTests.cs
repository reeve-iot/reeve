using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Ask;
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
        catch (PooledPluginCallException exception) when (exception.Code == PoolForwardCodes.NoHost)
        {
            return true;
        }
    }

    private static void RouteThroughTheClusterRouter(PoolForwardRig forward)
    {
        var ask = Substitute.For<IClusterAsk>();
        ask.AskBoundedAsync(default!, default!, default, default, default, default, default)
            .ReturnsForAnyArgs(Task.FromResult(AskResult.NoOwner));
        var router = new ClusterOwnerRouter(new ReplicaRelayEnvelope(new EphemeralDataProtectionProvider()), new Lazy<IClusterAsk>(ask), NullLogger<ClusterOwnerRouter>.Instance);
        forward.SenderRouter.AskOwnerAsync(
                Arg.Any<OwnerKey>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<OwnerBudget>(), Arg.Any<CancellationToken>())
            .Returns(call => router.AskOwnerAsync(call.ArgAt<OwnerKey>(0), call.ArgAt<string>(1), call.ArgAt<string>(2), call.ArgAt<OwnerBudget>(3), call.ArgAt<CancellationToken>(4)));
    }

    private static async Task<int> LargestForwardedAsync(Func<int, string> payloadOfLength)
    {
        var rig = new RemotePluginRig(InstanceContracts.AdapterDataFrames);
        RouteThroughTheClusterRouter(rig.Forward);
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
    public async Task A_plain_text_frame_forwards_up_to_within_a_kibibyte_of_the_inbound_message_limit()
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
