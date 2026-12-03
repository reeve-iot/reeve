using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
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
        await using var pair = new SessionPair();
        var rig = Register(pair);
        await pair.StartAsync();
        using var cancellation = new CancellationTokenSource();
        var slow = pair.A.CallAsync("slow", Json("null"), cancellationToken: cancellation.Token);
        await rig.Started.Task.WaitAsync(HangGuard);
        var sequel = SendAfterAsync(pair, slow);
        var held = pair.GateA.HoldNextWrite();

        await cancellation.CancelAsync();
        await held.WaitAsync(HangGuard);
        pair.GateA.ReleaseHeldWrite();

        await sequel.WaitAsync(HangGuard);
        (await rig.CancelSeenWhenSecondWasRead.Task.WaitAsync(HangGuard)).Should().BeTrue();
    }

    [Fact]
    public async Task A_request_sent_after_a_call_timed_out_is_read_after_its_cancel()
    {
        await using var pair = new SessionPair();
        var rig = Register(pair);
        await pair.StartAsync();
        var slow = pair.A.CallAsync("slow", Json("null"), Deadline);
        await rig.Started.Task.WaitAsync(HangGuard);
        var sequel = SendAfterAsync(pair, slow);
        var held = pair.GateA.HoldNextWrite();

        pair.TimeA.Advance(Deadline);
        await held.WaitAsync(HangGuard);
        pair.GateA.ReleaseHeldWrite();

        await sequel.WaitAsync(HangGuard);
        (await rig.CancelSeenWhenSecondWasRead.Task.WaitAsync(HangGuard)).Should().BeTrue();
    }

    [Fact]
    public async Task A_call_cancelled_while_its_request_waits_for_the_write_lock_writes_neither_request_nor_cancel()
    {
        await using var pair = new SessionPair();
        var neverRun = true;
        pair.B.Handle("never", (_, payload, _) =>
        {
            neverRun = false;
            return Task.FromResult(payload);
        });
        pair.B.Handle("barrier", (_, payload, _) => Task.FromResult(payload));
        await pair.StartAsync();
        var held = pair.GateA.HoldNextWrite();
        var earlier = pair.A.CallAsync("barrier", Json("1"));
        await held.WaitAsync(HangGuard);
        using var cancellation = new CancellationTokenSource();
        var queued = pair.A.CallAsync("never", Json("2"), cancellationToken: cancellation.Token);

        await cancellation.CancelAsync();
        var awaiting = () => queued.WaitAsync(HangGuard);
        await awaiting.Should().ThrowAsync<OperationCanceledException>();
        pair.GateA.ReleaseHeldWrite();

        (await earlier.WaitAsync(HangGuard)).GetInt32().Should().Be(1);
        (await pair.A.CallAsync("barrier", Json("3")).WaitAsync(HangGuard)).GetInt32().Should().Be(3);
        neverRun.Should().BeTrue();
    }

    [Fact]
    public async Task A_call_cancelled_while_its_request_is_being_written_is_followed_by_its_cancel()
    {
        await using var pair = new SessionPair();
        var rig = Register(pair);
        await pair.StartAsync();
        using var cancellation = new CancellationTokenSource();
        var held = pair.GateA.HoldNextWrite();
        var slow = pair.A.CallAsync("slow", Json("null"), cancellationToken: cancellation.Token);
        await held.WaitAsync(HangGuard);
        var sequel = SendAfterAsync(pair, slow);

        await cancellation.CancelAsync();
        pair.GateA.ReleaseHeldWrite();

        await sequel.WaitAsync(HangGuard);
        (await rig.CancelSeenWhenSecondWasRead.Task.WaitAsync(HangGuard)).Should().BeTrue();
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

    private static async Task SendAfterAsync(SessionPair pair, Task<JsonElement> ended)
    {
        try
        {
            await ended;
        }
        catch (Exception exception) when (exception is OperationCanceledException or PoolCallException)
        {
        }

        await pair.A.CallAsync("second", Json("null"));
    }

    private static Registered Register(SessionPair pair)
    {
        var rig = new Registered();
        pair.B.Handle("slow", async (_, _, cancellationToken) =>
        {
            rig.SlowToken = cancellationToken;
            rig.Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json("null");
        });
        pair.B.Handle("second", (_, payload, _) =>
        {
            rig.CancelSeenWhenSecondWasRead.TrySetResult(!rig.Started.Task.IsCompleted || rig.SlowToken.IsCancellationRequested);
            return Task.FromResult(payload);
        });
        return rig;
    }

    private sealed class Registered
    {
        public TaskCompletionSource Started { get; } = NewSignal();

        public CancellationToken SlowToken { get; set; }

        public TaskCompletionSource<bool> CancelSeenWhenSecondWasRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
