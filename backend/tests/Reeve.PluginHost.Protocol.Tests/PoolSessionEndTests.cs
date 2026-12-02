using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolSessionEndTests
{
    public enum EndingKind
    {
        PeerClosed,
        LivenessLost,
        ProtocolError,
        Disposal,
    }

    [Theory]
    [InlineData(EndingKind.PeerClosed, PoolSessionEnd.PeerClosed)]
    [InlineData(EndingKind.LivenessLost, PoolSessionEnd.LivenessLost)]
    [InlineData(EndingKind.ProtocolError, PoolSessionEnd.ProtocolError)]
    [InlineData(EndingKind.Disposal, PoolSessionEnd.Closed)]
    public async Task Ended_is_cancelled_when_the_session_ends(EndingKind kind, PoolSessionEnd expected)
    {
        await using var streams = new DuplexStreams();
        var time = new FakeTimeProvider();
        await using var session = new PoolSession(streams.AInput, streams.AOutput, new PoolSessionOptions(), time, NullLogger.Instance);
        var run = session.RunAsync(CancellationToken.None);
        session.Ended.IsCancellationRequested.Should().BeFalse();

        switch (kind)
        {
            case EndingKind.PeerClosed:
                await streams.BOutput.DisposeAsync();
                break;
            case EndingKind.LivenessLost:
                time.Advance(TimeSpan.FromSeconds(15));
                break;
            case EndingKind.ProtocolError:
                await streams.BOutput.WriteAsync(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });
                await streams.BOutput.FlushAsync();
                break;
            case EndingKind.Disposal:
                await session.DisposeAsync();
                break;
        }

        (await run.WaitAsync(TimeSpan.FromSeconds(60))).Should().Be(expected);
        session.Ended.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task A_callback_on_Ended_that_blocks_does_not_hold_the_end_of_the_session()
    {
        await using var streams = new DuplexStreams();
        await using var session = new PoolSession(streams.AInput, streams.AOutput, new PoolSessionOptions(), new FakeTimeProvider(), NullLogger.Instance);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        session.Ended.Register(() =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(60));
        });
        var run = session.RunAsync(CancellationToken.None);

        try
        {
            await streams.BOutput.DisposeAsync();

            (await run.WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(PoolSessionEnd.PeerClosed);
            (await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(30)))).Should().BeTrue("the callback on Ended should have run on another thread");
        }
        finally
        {
            release.Set();
        }
    }
}
