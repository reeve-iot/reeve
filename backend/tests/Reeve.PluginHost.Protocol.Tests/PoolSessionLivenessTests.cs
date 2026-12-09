using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolSessionLivenessTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private const int HeartbeatFrameBytes = 5;

    [Fact]
    public async Task Silence_for_the_liveness_timeout_ends_the_session()
    {
        await using var rig = new Rig();
        var run = rig.RunA();

        rig.TimeA.Advance(TimeSpan.FromSeconds(15));

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.LivenessLost);
    }

    [Fact]
    public async Task A_frame_still_arriving_when_liveness_is_lost_is_reported()
    {
        await using var rig = new Rig();
        var run = rig.RunA();
        await rig.Streams.BOutput.WriteAsync(new byte[] { 0, 0, 0, 9 });
        await rig.Streams.BOutput.FlushAsync();
        await rig.AInput.WhenReadStartedAfter(4);

        rig.TimeA.Advance(TimeSpan.FromSeconds(15));

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.LivenessLost);
        rig.A.LivenessLostWhileFrameArriving.Should().BeTrue();
    }

    [Fact]
    public async Task Silence_between_frames_is_reported_without_a_frame_arriving()
    {
        await using var rig = new Rig();
        var run = rig.RunA();
        await rig.WriteToA(new PoolFrame(PoolFrameKind.Heartbeat, ReadOnlyMemory<byte>.Empty));
        await rig.AInput.WhenReadStartedAfter(5);

        rig.TimeA.Advance(TimeSpan.FromSeconds(15));

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.LivenessLost);
        rig.A.LivenessLostWhileFrameArriving.Should().BeFalse();
    }

    [Fact]
    public async Task Heartbeats_keep_two_idle_sessions_alive()
    {
        await using var rig = new Rig();
        var runA = rig.RunA();
        var runB = rig.RunB();

        for (var step = 1; step <= 12; step++)
        {
            rig.TimeA.Advance(TimeSpan.FromSeconds(5));
            rig.TimeB.Advance(TimeSpan.FromSeconds(5));
            await Task.WhenAll(
                rig.AInput.WhenReadStartedAfter(step * HeartbeatFrameBytes),
                rig.BInput.WhenReadStartedAfter(step * HeartbeatFrameBytes));
        }

        runA.IsCompleted.Should().BeFalse();
        runB.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task The_peer_closing_its_stream_ends_the_session_as_peer_closed()
    {
        await using var rig = new Rig();
        var run = rig.RunA();

        await rig.Streams.BOutput.DisposeAsync();

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.PeerClosed);
    }

    [Fact]
    public async Task A_read_that_fails_ends_the_session_as_peer_closed()
    {
        await using var streams = new DuplexStreams();
        var input = new FailingReadStream(streams.AInput);
        var session = new PoolSession(input, streams.AOutput, new PoolSessionOptions(), new FakeTimeProvider(), NullLogger.Instance);
        var run = session.RunAsync(CancellationToken.None);
        var call = session.CallAsync("park", JsonDocument.Parse("null").RootElement);

        input.Fail();

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.PeerClosed);
        var awaiting = () => call.WaitAsync(HangGuard);
        (await awaiting.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task Garbage_ends_the_session_as_a_protocol_error()
    {
        await using var rig = new Rig();
        var run = rig.RunA();

        await rig.Streams.BOutput.WriteAsync(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });
        await rig.Streams.BOutput.FlushAsync();

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.ProtocolError);
    }

    [Fact]
    public async Task A_hello_after_the_session_started_is_a_protocol_error()
    {
        await using var rig = new Rig();
        var run = rig.RunA();

        await rig.WriteToA(PoolProtocolJson.ToFrame(PoolFrameKind.Hello, new PoolHello("build", "pool", Guid.NewGuid(), 1), PoolProtocolJson.Default.PoolHello));

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.ProtocolError);
    }

    [Fact]
    public async Task Cancelling_run_ends_the_session_as_closed()
    {
        await using var rig = new Rig();
        var run = rig.RunA();

        await rig.StopA.CancelAsync();

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.Closed);
    }

    [Fact]
    public async Task A_pending_call_fails_when_the_session_ends()
    {
        await using var rig = new Rig();
        var started = NewSignal();
        var release = NewSignal();
        rig.B.Handle("park", async (_, payload, _) =>
        {
            started.TrySetResult();
            await release.Task;
            return payload;
        });
        _ = rig.RunA();
        _ = rig.RunB();
        var call = rig.A.CallAsync("park", Json("null"));
        await started.Task.WaitAsync(HangGuard);

        await rig.Streams.BOutput.DisposeAsync();

        var awaiting = () => call.WaitAsync(HangGuard);
        (await awaiting.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        release.SetResult();
    }

    [Fact]
    public async Task A_running_handler_is_cancelled_when_the_session_ends()
    {
        await using var rig = new Rig();
        var started = NewSignal();
        var handlerCancelled = NewSignal();
        rig.B.Handle("park", async (_, _, cancellationToken) =>
        {
            cancellationToken.Register(() => handlerCancelled.TrySetResult());
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json("null");
        });
        _ = rig.RunA();
        var runB = rig.RunB();
        _ = rig.A.CallAsync("park", Json("null"));
        await started.Task.WaitAsync(HangGuard);

        await rig.StopB.CancelAsync();

        (await runB.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.Closed);
        await handlerCancelled.Task.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_request_reusing_a_running_id_is_a_protocol_error()
    {
        await using var rig = new Rig();
        var started = NewSignal();
        var handlerCancelled = NewSignal();
        rig.A.Handle("park", async (_, _, cancellationToken) =>
        {
            cancellationToken.Register(() => handlerCancelled.TrySetResult());
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json("null");
        });
        var run = rig.RunA();
        var request = PoolProtocolJson.ToFrame(PoolFrameKind.Request, new PoolRequest(1, "park", Json("null"), null, null), PoolProtocolJson.Default.PoolRequest);
        await rig.WriteToA(request);
        await started.Task.WaitAsync(HangGuard);

        await rig.WriteToA(request);

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.ProtocolError);
        await handlerCancelled.Task.WaitAsync(HangGuard);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task A_request_with_a_non_positive_deadline_is_a_protocol_error(int deadlineMilliseconds)
    {
        await using var rig = new Rig();
        var invoked = false;
        rig.A.Handle("echo", (_, payload, _) =>
        {
            invoked = true;
            return Task.FromResult(payload);
        });
        var run = rig.RunA();

        await rig.WriteToA(PoolProtocolJson.ToFrame(PoolFrameKind.Request, new PoolRequest(1, "echo", Json("null"), deadlineMilliseconds, null), PoolProtocolJson.Default.PoolRequest));

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.ProtocolError);
        invoked.Should().BeFalse();
    }

    [Theory]
    [InlineData("{\"id\":7,\"ok\":true,\"payload\":1,\"error\":{\"code\":\"x\",\"message\":\"y\"}}")]
    [InlineData("{\"id\":7,\"ok\":false}")]
    [InlineData("{\"id\":7,\"ok\":false,\"payload\":1,\"error\":{\"code\":\"x\",\"message\":\"y\"}}")]
    public async Task A_response_that_is_neither_an_answer_nor_an_error_is_a_protocol_error(string json)
    {
        await using var rig = new Rig();
        var run = rig.RunA();

        await rig.WriteToA(new PoolFrame(PoolFrameKind.Response, System.Text.Encoding.UTF8.GetBytes(json)));

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.ProtocolError);
    }

    [Fact]
    public async Task A_handler_can_answer_null()
    {
        await using var rig = new Rig();
        rig.B.Handle("null", (_, _, _) => Task.FromResult(default(JsonElement)));
        rig.B.Handle("echo", (_, payload, _) => Task.FromResult(payload));
        _ = rig.RunA();
        _ = rig.RunB();

        var answer = await rig.A.CallAsync("null", Json("1"));

        answer.ValueKind.Should().Be(JsonValueKind.Null);
        (await rig.A.CallAsync("echo", Json("1"))).GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task A_handler_whose_cancellation_callback_throws_does_not_stop_the_session_ending()
    {
        await using var rig = new Rig();
        var firstStarted = NewSignal();
        var secondStarted = NewSignal();
        var secondCancelled = NewSignal();
        var peerCallStarted = NewSignal();
        var release = NewSignal();
        rig.B.Handle("first", async (_, _, cancellationToken) =>
        {
            cancellationToken.Register(() => throw new InvalidOperationException("callback failure"));
            firstStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json("null");
        });
        rig.B.Handle("second", async (_, _, cancellationToken) =>
        {
            cancellationToken.Register(() => secondCancelled.TrySetResult());
            secondStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json("null");
        });
        rig.A.Handle("park", async (_, payload, _) =>
        {
            peerCallStarted.TrySetResult();
            await release.Task;
            return payload;
        });
        _ = rig.RunA();
        var runB = rig.RunB();
        _ = rig.A.CallAsync("first", Json("null"));
        _ = rig.A.CallAsync("second", Json("null"));
        var pendingToPeer = rig.B.CallAsync("park", Json("null"));
        await Task.WhenAll(firstStarted.Task, secondStarted.Task, peerCallStarted.Task);

        await rig.StopB.CancelAsync();

        (await runB.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.Closed);
        await secondCancelled.Task.WaitAsync(HangGuard);
        var awaiting = () => pendingToPeer.WaitAsync(HangGuard);
        (await awaiting.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        release.SetResult();
    }

    [Fact]
    public async Task A_cancel_frame_for_a_handler_whose_callback_throws_keeps_the_session_running()
    {
        await using var rig = new Rig();
        var started = NewSignal();
        var callbackRan = NewSignal();
        rig.B.Handle("park", async (_, _, cancellationToken) =>
        {
            cancellationToken.Register(() =>
            {
                callbackRan.TrySetResult();
                throw new InvalidOperationException("callback failure");
            });
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json("null");
        });
        rig.B.Handle("echo", (_, payload, _) => Task.FromResult(payload));
        _ = rig.RunA();
        var runB = rig.RunB();
        using var cancellation = new CancellationTokenSource();
        var cancelled = rig.A.CallAsync("park", Json("null"), cancellationToken: cancellation.Token);
        await started.Task.WaitAsync(HangGuard);

        await cancellation.CancelAsync();
        await callbackRan.Task.WaitAsync(HangGuard);

        var awaiting = () => cancelled.WaitAsync(HangGuard);
        await awaiting.Should().ThrowAsync<OperationCanceledException>();
        (await rig.A.CallAsync("echo", Json("1"))).GetInt32().Should().Be(1);
        runB.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_deadline_for_a_handler_whose_callback_throws_is_still_answered()
    {
        await using var rig = new Rig();
        var started = NewSignal();
        rig.B.Handle("park", async (_, _, cancellationToken) =>
        {
            cancellationToken.Register(() => throw new InvalidOperationException("callback failure"));
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json("null");
        });
        rig.B.Handle("echo", (_, payload, _) => Task.FromResult(payload));
        _ = rig.RunA();
        _ = rig.RunB();
        var call = rig.A.CallAsync("park", Json("null"), deadline: TimeSpan.FromSeconds(2));
        await started.Task.WaitAsync(HangGuard);

        rig.TimeB.Advance(TimeSpan.FromSeconds(2));

        var awaiting = () => call.WaitAsync(HangGuard);
        (await awaiting.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        (await rig.A.CallAsync("echo", Json("1"))).GetInt32().Should().Be(1);
    }

    [Theory]
    [InlineData(0, 15, 64)]
    [InlineData(5, 9, 64)]
    [InlineData(5, 15, 0)]
    public void Options_out_of_range_are_refused(int heartbeatSeconds, int livenessSeconds, int maxInbound)
    {
        var options = new PoolSessionOptions
        {
            HeartbeatInterval = TimeSpan.FromSeconds(heartbeatSeconds),
            LivenessTimeout = TimeSpan.FromSeconds(livenessSeconds),
            MaxConcurrentInbound = maxInbound,
        };

        var create = () => new PoolSession(Stream.Null, Stream.Null, options, TimeProvider.System, NullLogger.Instance);

        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Rig : IAsyncDisposable
    {
        private readonly CancellationTokenSource shutdown = new();
        private Task<PoolSessionEnd>? runA;
        private Task<PoolSessionEnd>? runB;

        public Rig()
        {
            Streams = new DuplexStreams();
            AInput = new ObservedStream(Streams.AInput);
            BInput = new ObservedStream(Streams.BInput);
            TimeA = new FakeTimeProvider();
            TimeB = new FakeTimeProvider();
            var options = new PoolSessionOptions();
            A = new PoolSession(AInput, Streams.AOutput, options, TimeA, NullLogger.Instance);
            B = new PoolSession(BInput, Streams.BOutput, options, TimeB, NullLogger.Instance);
            StopA = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            StopB = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        }

        public DuplexStreams Streams { get; }
        public ObservedStream AInput { get; }
        public ObservedStream BInput { get; }
        public FakeTimeProvider TimeA { get; }
        public FakeTimeProvider TimeB { get; }
        public PoolSession A { get; }
        public PoolSession B { get; }
        public CancellationTokenSource StopA { get; }
        public CancellationTokenSource StopB { get; }

        public Task<PoolSessionEnd> RunA() => runA = A.RunAsync(StopA.Token);

        public Task<PoolSessionEnd> RunB() => runB = B.RunAsync(StopB.Token);

        public async Task WriteToA(PoolFrame frame) =>
            await PoolFrameCodec.WriteAsync(Streams.BOutput, frame, CancellationToken.None);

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
            await Streams.DisposeAsync();
            StopA.Dispose();
            StopB.Dispose();
            shutdown.Dispose();
        }
    }
}
