using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolSessionEndTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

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

    [Fact]
    public async Task A_caller_that_sees_session_ended_finds_the_session_ended()
    {
        var input = new CallingInputStream();
        await using var session = new PoolSession(input, Stream.Null, new PoolSessionOptions(), new FakeTimeProvider(), NullLogger.Instance);
        input.Session = session;
        using var shutdown = new CancellationTokenSource();
        var run = session.RunAsync(shutdown.Token);
        await input.Reading.Task.WaitAsync(HangGuard);

        await shutdown.CancelAsync();

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.Closed);
        var observation = await input.Observed.Task.WaitAsync(HangGuard);
        observation.Code.Should().Be(PoolCallCodes.SessionEnded);
        observation.EndedCancelled.Should().BeTrue();
    }

    [Fact]
    public async Task A_failed_write_ends_the_session()
    {
        await using var streams = new DuplexStreams();
        await using var session = new PoolSession(streams.AInput, new BrokenOutputStream(), new PoolSessionOptions(), new FakeTimeProvider(), NullLogger.Instance);
        var run = session.RunAsync(CancellationToken.None);

        var call = () => session.CallAsync("target", JsonDocument.Parse("null").RootElement.Clone()).WaitAsync(HangGuard);

        var thrown = await call.Should().ThrowAsync<PoolCallException>();
        thrown.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.PeerClosed);
        session.Ended.IsCancellationRequested.Should().BeTrue();
    }

    private sealed record Observation(string Code, bool EndedCancelled);

    private sealed class CallingInputStream : Stream
    {
        public PoolSession? Session { get; set; }

        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<Observation> Observed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var never = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() =>
            {
                var call = Session!.CallAsync("target", JsonDocument.Parse("null").RootElement.Clone());
                var code = call.Exception?.InnerException is PoolCallException exception ? exception.Code : "none";
                Observed.TrySetResult(new Observation(code, Session.Ended.IsCancellationRequested));
                never.TrySetCanceled(cancellationToken);
            });
            Reading.TrySetResult();
            return new ValueTask<int>(never.Task);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BrokenOutputStream : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("The output is broken.");

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("The output is broken.");
    }
}
