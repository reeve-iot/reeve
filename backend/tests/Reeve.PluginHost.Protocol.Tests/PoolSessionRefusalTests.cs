using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolSessionRefusalTests
{
    private const int Requests = 200;

    [Fact]
    public async Task A_peer_that_floods_unknown_targets_without_reading_is_ended_by_liveness()
    {
        await using var streams = new DuplexStreams();
        var input = new ObservedStream(streams.AInput);
        var output = new BlockingWriteStream(streams.AOutput, 4);
        var time = new FakeTimeProvider();
        var session = new PoolSession(input, output, new PoolSessionOptions(), time, NullLogger.Instance);
        var run = session.RunAsync(CancellationToken.None);
        long total = 0;
        for (var id = 1; id <= Requests; id++)
        {
            var frame = PoolProtocolJson.ToFrame(
                PoolFrameKind.Request,
                new PoolRequest(id, "unknown", JsonDocument.Parse("null").RootElement, null, null),
                PoolProtocolJson.Default.PoolRequest);
            total += frame.Payload.Length + 5;
            await PoolFrameCodec.WriteAsync(streams.BOutput, frame, CancellationToken.None);
        }

        await output.Blocked.WaitAsync(TimeSpan.FromSeconds(60));
        time.Advance(TimeSpan.FromSeconds(15));

        (await run.WaitAsync(TimeSpan.FromSeconds(60))).Should().Be(PoolSessionEnd.LivenessLost);
        input.WhenReadStartedAfter(total).IsCompleted.Should().BeFalse();
        await session.DisposeAsync();
    }
}
