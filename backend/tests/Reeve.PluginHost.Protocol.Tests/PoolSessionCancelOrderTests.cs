using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolSessionCancelOrderTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(1);

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task A_request_sent_after_a_call_was_cancelled_is_read_after_its_cancel()
    {
        await using var pair = new RecordedPair();
        var started = NewSignal();
        pair.B.Handle("slow", ParkingHandler(started));
        pair.B.Handle("second", EchoHandler);
        pair.Start();
        using var cancellation = new CancellationTokenSource();
        var slow = pair.A.CallAsync("slow", Json("null"), cancellationToken: cancellation.Token);
        await started.Task.WaitAsync(HangGuard);
        var sequel = SendAfterAsync(pair.A, slow);
        var held = pair.Gate.HoldNextWrite();

        await cancellation.CancelAsync();
        await held.WaitAsync(HangGuard);
        pair.Gate.ReleaseHeldWrite();

        await sequel.WaitAsync(HangGuard);
        await AssertRequestCancelRequestAsync(pair, "slow", "second");
    }

    [Fact]
    public async Task A_request_sent_after_a_call_timed_out_is_read_after_its_cancel()
    {
        await using var pair = new RecordedPair();
        var started = NewSignal();
        pair.B.Handle("slow", ParkingHandler(started));
        pair.B.Handle("second", EchoHandler);
        pair.Start();
        var slow = pair.A.CallAsync("slow", Json("null"), Deadline);
        await started.Task.WaitAsync(HangGuard);
        var sequel = SendAfterAsync(pair.A, slow);
        var held = pair.Gate.HoldNextWrite();

        pair.TimeA.Advance(Deadline);
        await held.WaitAsync(HangGuard);
        pair.Gate.ReleaseHeldWrite();

        await sequel.WaitAsync(HangGuard);
        await AssertRequestCancelRequestAsync(pair, "slow", "second");
    }

    [Fact]
    public async Task A_call_cancelled_while_its_request_waits_for_the_write_lock_writes_neither_request_nor_cancel()
    {
        await using var pair = new RecordedPair();
        pair.B.Handle("never", EchoHandler);
        pair.B.Handle("barrier", EchoHandler);
        pair.Start();
        var held = pair.Gate.HoldNextWrite();
        var earlier = pair.A.CallAsync("barrier", Json("1"));
        await held.WaitAsync(HangGuard);
        using var cancellation = new CancellationTokenSource();
        var queued = pair.A.CallAsync("never", Json("2"), cancellationToken: cancellation.Token);

        await cancellation.CancelAsync();
        var awaiting = () => queued.WaitAsync(HangGuard);
        await awaiting.Should().ThrowAsync<OperationCanceledException>();
        pair.Gate.ReleaseHeldWrite();

        (await earlier.WaitAsync(HangGuard)).GetInt32().Should().Be(1);
        (await pair.A.CallAsync("barrier", Json("3")).WaitAsync(HangGuard)).GetInt32().Should().Be(3);
        var frames = await pair.WrittenAsync();
        frames.Should().NotContain(frame => frame.Kind == PoolFrameKind.Cancel);
        frames.Should().NotContain(frame => frame.Target == "never");
        frames.Select(frame => (frame.Kind, frame.Target)).Should().Equal((PoolFrameKind.Request, "barrier"), (PoolFrameKind.Request, "barrier"));
    }

    [Fact]
    public async Task A_call_cancelled_while_its_request_is_being_written_is_followed_by_its_cancel()
    {
        await using var pair = new RecordedPair();
        var started = NewSignal();
        pair.B.Handle("slow", ParkingHandler(started));
        pair.B.Handle("second", EchoHandler);
        pair.Start();
        using var cancellation = new CancellationTokenSource();
        var held = pair.Gate.HoldNextWrite();
        var slow = pair.A.CallAsync("slow", Json("null"), cancellationToken: cancellation.Token);
        await held.WaitAsync(HangGuard);
        var sequel = SendAfterAsync(pair.A, slow);

        await cancellation.CancelAsync();
        pair.Gate.ReleaseHeldWrite();

        await sequel.WaitAsync(HangGuard);
        await AssertRequestCancelRequestAsync(pair, "slow", "second");
    }

    [Fact]
    public async Task A_cancelled_call_completes_even_when_its_cancel_cannot_be_written()
    {
        await using var streams = new DuplexStreams();
        var output = new FaultableStream(streams.AOutput);
        var a = new PoolSession(streams.AInput, output, new PoolSessionOptions(), new FakeTimeProvider(), NullLogger.Instance);
        var b = new PoolSession(streams.BInput, streams.BOutput, new PoolSessionOptions(), new FakeTimeProvider(), NullLogger.Instance);
        var started = NewSignal();
        b.Handle("slow", async (_, _, cancellationToken) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json("null");
        });
        using var shutdown = new CancellationTokenSource();
        var runA = a.RunAsync(shutdown.Token);
        var runB = b.RunAsync(shutdown.Token);
        try
        {
            using var cancellation = new CancellationTokenSource();
            var slow = a.CallAsync("slow", Json("null"), cancellationToken: cancellation.Token);
            await started.Task.WaitAsync(HangGuard);
            output.FailWrites();

            await cancellation.CancelAsync();

            var awaiting = () => slow.WaitAsync(HangGuard);
            await awaiting.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            await shutdown.CancelAsync();
            await runA.WaitAsync(HangGuard);
            await runB.WaitAsync(HangGuard);
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    private static Task<JsonElement> EchoHandler(PoolRequestContext context, JsonElement payload, CancellationToken cancellationToken) =>
        Task.FromResult(payload);

    private static PoolRequestHandler ParkingHandler(TaskCompletionSource started) =>
        async (_, _, cancellationToken) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json("null");
        };

    private static async Task SendAfterAsync(PoolSession caller, Task<JsonElement> ended)
    {
        try
        {
            await ended;
        }
        catch (Exception exception) when (exception is OperationCanceledException or PoolCallException)
        {
        }

        await caller.CallAsync("second", Json("null"));
    }

    private static async Task AssertRequestCancelRequestAsync(RecordedPair pair, string first, string later)
    {
        var frames = await pair.WrittenAsync();
        frames.Select(frame => frame.Kind).Should().Equal(PoolFrameKind.Request, PoolFrameKind.Cancel, PoolFrameKind.Request);
        frames[0].Target.Should().Be(first);
        frames[1].Id.Should().Be(frames[0].Id);
        frames[2].Target.Should().Be(later);
    }

    private sealed record WrittenFrame(PoolFrameKind Kind, long Id, string? Target);

    private sealed class RecordedPair : IAsyncDisposable
    {
        private readonly DuplexStreams streams = new();
        private readonly CancellationTokenSource shutdown = new();
        private Task<PoolSessionEnd>? runA;
        private Task<PoolSessionEnd>? runB;

        public RecordedPair()
        {
            Gate = new GatedStream(streams.AOutput);
            Recording = new RecordingStream(Gate);
            TimeA = new FakeTimeProvider();
            A = new PoolSession(streams.AInput, Recording, new PoolSessionOptions(), TimeA, NullLogger.Instance);
            B = new PoolSession(streams.BInput, streams.BOutput, new PoolSessionOptions(), new FakeTimeProvider(), NullLogger.Instance);
        }

        public GatedStream Gate { get; }

        public RecordingStream Recording { get; }

        public FakeTimeProvider TimeA { get; }

        public PoolSession A { get; }

        public PoolSession B { get; }

        public void Start()
        {
            runA = A.RunAsync(shutdown.Token);
            runB = B.RunAsync(shutdown.Token);
        }

        public async Task<IReadOnlyList<WrittenFrame>> WrittenAsync()
        {
            List<WrittenFrame> frames = [];
            foreach (var bytes in Recording.Writes)
            {
                var frame = (await PoolFrameCodec.ReadAsync(new MemoryStream(bytes), CancellationToken.None))!.Value;
                switch (frame.Kind)
                {
                    case PoolFrameKind.Request:
                        var request = PoolProtocolJson.FromFrame(frame, PoolProtocolJson.Default.PoolRequest);
                        frames.Add(new WrittenFrame(frame.Kind, request.Id, request.Target));
                        break;
                    case PoolFrameKind.Cancel:
                        frames.Add(new WrittenFrame(frame.Kind, PoolProtocolJson.FromFrame(frame, PoolProtocolJson.Default.PoolCancel).Id, null));
                        break;
                }
            }

            return frames;
        }

        public async ValueTask DisposeAsync()
        {
            await shutdown.CancelAsync();
            if (runA is not null)
            {
                await runA.WaitAsync(HangGuard);
            }

            if (runB is not null)
            {
                await runB.WaitAsync(HangGuard);
            }

            await A.DisposeAsync();
            await B.DisposeAsync();
            await streams.DisposeAsync();
            shutdown.Dispose();
        }
    }

    private sealed class RecordingStream(Stream inner) : Stream
    {
        private readonly object gate = new();
        private readonly List<byte[]> writes = [];

        public IReadOnlyList<byte[]> Writes
        {
            get
            {
                lock (gate)
                {
                    return [.. writes];
                }
            }
        }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                writes.Add(buffer.ToArray());
            }

            return inner.WriteAsync(buffer, cancellationToken);
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }

    private sealed class FaultableStream(Stream inner) : Stream
    {
        private volatile bool failing;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void FailWrites() => failing = true;

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            failing ? throw new IOException("The output is broken.") : inner.WriteAsync(buffer, cancellationToken);

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}
