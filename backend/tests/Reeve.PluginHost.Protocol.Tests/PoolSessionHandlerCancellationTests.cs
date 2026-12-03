using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed class PoolSessionHandlerCancellationTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_cancel_frame_whose_callback_blocks_does_not_stop_the_read_loop()
    {
        await using var pair = new SessionPair();
        var entered = NewSignal();
        var started = NewSignal();
        var releaseCallback = new ManualResetEventSlim();
        var releaseHandler = NewSignal();
        pair.B.Handle("park", async (_, payload, cancellationToken) =>
        {
            cancellationToken.Register(() =>
            {
                entered.TrySetResult();
                releaseCallback.Wait();
            });
            started.TrySetResult();
            await releaseHandler.Task;
            return payload;
        });
        pair.B.Handle("echo", (_, payload, _) => Task.FromResult(payload));
        await pair.StartAsync();
        try
        {
            using var cancellation = new CancellationTokenSource();
            var parked = pair.A.CallAsync("park", Json("null"), cancellationToken: cancellation.Token);
            await started.Task.WaitAsync(HangGuard);
            await cancellation.CancelAsync();
            await entered.Task.WaitAsync(HangGuard);

            var echoed = await pair.A.CallAsync("echo", Json("1")).WaitAsync(HangGuard);

            echoed.GetInt32().Should().Be(1, "the second request is answered while the first callback is still blocked");
            var awaiting = () => parked.WaitAsync(HangGuard);
            await awaiting.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            releaseCallback.Set();
            releaseHandler.TrySetResult();
        }
    }

    [Fact]
    public async Task A_deadline_whose_callback_blocks_does_not_stop_the_read_loop()
    {
        await using var pair = new SessionPair();
        var entered = NewSignal();
        var started = NewSignal();
        var releaseCallback = new ManualResetEventSlim();
        var releaseHandler = NewSignal();
        pair.B.Handle("park", async (_, payload, cancellationToken) =>
        {
            cancellationToken.Register(() =>
            {
                entered.TrySetResult();
                releaseCallback.Wait();
            });
            started.TrySetResult();
            await releaseHandler.Task;
            return payload;
        });
        pair.B.Handle("echo", (_, payload, _) => Task.FromResult(payload));
        await pair.StartAsync();
        try
        {
            var parked = pair.A.CallAsync("park", Json("null"), deadline: TimeSpan.FromSeconds(2));
            await started.Task.WaitAsync(HangGuard);

            var advance = Task.Run(() => pair.TimeB.Advance(TimeSpan.FromSeconds(2)));
            await advance.WaitAsync(HangGuard);
            await entered.Task.WaitAsync(HangGuard);
            var echoed = await pair.A.CallAsync("echo", Json("1")).WaitAsync(HangGuard);

            echoed.GetInt32().Should().Be(1, "the second request is answered while the first callback is still blocked");
            releaseHandler.TrySetResult();
            var awaiting = () => parked.WaitAsync(HangGuard);
            (await awaiting.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        }
        finally
        {
            releaseCallback.Set();
            releaseHandler.TrySetResult();
        }
    }

    [Fact]
    public async Task Ending_the_session_returns_while_a_cancellation_callback_blocks()
    {
        await using var pair = new SessionPair();
        var entered = NewSignal();
        var started = NewSignal();
        var peerCallStarted = NewSignal();
        var releaseCallback = new ManualResetEventSlim();
        var releaseHandler = NewSignal();
        var releasePeer = NewSignal();
        pair.A.Handle("park", async (_, payload, cancellationToken) =>
        {
            cancellationToken.Register(() =>
            {
                entered.TrySetResult();
                releaseCallback.Wait();
            });
            started.TrySetResult();
            await releaseHandler.Task;
            return payload;
        });
        pair.B.Handle("park", async (_, payload, _) =>
        {
            peerCallStarted.TrySetResult();
            await releasePeer.Task;
            return payload;
        });
        await pair.StartAsync();
        try
        {
            _ = pair.B.CallAsync("park", Json("null"));
            var outbound = pair.A.CallAsync("park", Json("null"));
            await Task.WhenAll(started.Task, peerCallStarted.Task).WaitAsync(HangGuard);

            await pair.StopAAsync().WaitAsync(HangGuard);

            await entered.Task.WaitAsync(HangGuard);
            var awaiting = () => outbound.WaitAsync(HangGuard);
            (await awaiting.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        }
        finally
        {
            releaseCallback.Set();
            releaseHandler.TrySetResult();
            releasePeer.TrySetResult();
        }
    }

    [Fact]
    public async Task A_cancellation_callback_that_throws_is_logged_at_error()
    {
        await using var peer = new RawPeer();
        var started = NewSignal();
        peer.Session.Handle("park", async (_, _, cancellationToken) =>
        {
            cancellationToken.Register(() => throw new InvalidOperationException("callback failure"));
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json("null");
        });
        _ = peer.Start();
        await peer.SendRequestAsync(1, "park", deadlineMs: 2000);
        await started.Task.WaitAsync(HangGuard);

        peer.Time.Advance(TimeSpan.FromSeconds(2));

        var response = await peer.ReadResponseAsync();
        response.Error!.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        await peer.Logger.WaitForAsync(entry => entry.Level == LogLevel.Error && entry.Exception != null, HangGuard);
        peer.Logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Error && entry.Exception != null)
            .Which.Exception.Should().BeOfType<AggregateException>().Which.InnerExceptions.Should().ContainSingle().Which.Message.Should().Be("callback failure");
    }

    [Fact]
    public async Task A_protocol_error_is_logged_with_its_code()
    {
        await using var peer = new RawPeer();
        var started = NewSignal();
        peer.Session.Handle("park", async (_, _, cancellationToken) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json("null");
        });
        var run = peer.Start();
        await peer.SendRequestAsync(1, "park");
        await started.Task.WaitAsync(HangGuard);

        await peer.SendRequestAsync(1, "park");

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.ProtocolError);
        var warning = peer.Logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Subject;
        warning.Message.Should().Contain("request_id_duplicate");
    }

    [Fact]
    public async Task A_frame_that_makes_the_reader_throw_ends_the_session_with_a_protocol_error()
    {
        await using var peer = new RawPeer();
        peer.Session.Handle("x", (_, payload, _) => Task.FromResult(payload));
        var run = peer.Start();

        await peer.SendRawAsync(PoolFrameKind.Request, """{"id":1,"target":"x","payload":null,"meta":{"lane":null}}""");

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.ProtocolError);
        peer.Logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Error && entry.Exception != null);
        await peer.Session.DisposeAsync().AsTask().WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_response_for_a_call_that_is_no_longer_pending_is_dropped()
    {
        await using var peer = new RawPeer();
        var run = peer.Start();
        using var cancellation = new CancellationTokenSource();
        var cancelled = peer.Session.CallAsync("x", Json("null"), cancellationToken: cancellation.Token);
        var cancelledId = (await peer.ReadFrameAsync()).Id;
        await cancellation.CancelAsync();
        await peer.ReadCancelAsync();

        await peer.SendRawAsync(PoolFrameKind.Response, $$"""{"id":{{cancelledId}},"ok":true,"payload":1}""");
        await peer.SendRawAsync(PoolFrameKind.Response, """{"id":9999,"ok":true,"payload":1}""");
        var next = peer.Session.CallAsync("x", Json("null"));
        var nextId = (await peer.ReadFrameAsync()).Id;
        await peer.SendRawAsync(PoolFrameKind.Response, $$"""{"id":{{nextId}},"ok":true,"payload":2}""");

        (await next.WaitAsync(HangGuard)).GetInt32().Should().Be(2);
        var awaiting = () => cancelled.WaitAsync(HangGuard);
        await awaiting.Should().ThrowAsync<OperationCanceledException>();
        run.IsCompleted.Should().BeFalse();
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class RawPeer : IAsyncDisposable
    {
        private readonly DuplexStreams streams = new();
        private readonly CancellationTokenSource shutdown = new();
        private Task<PoolSessionEnd>? run;

        public RawPeer()
        {
            Logger = new RecordingLogger();
            Time = new FakeTimeProvider();
            Session = new PoolSession(streams.AInput, streams.AOutput, new PoolSessionOptions(), Time, Logger);
        }

        public RecordingLogger Logger { get; }
        public FakeTimeProvider Time { get; }
        public PoolSession Session { get; }

        public Task<PoolSessionEnd> Start() => run = Session.RunAsync(shutdown.Token);

        public Task SendRequestAsync(long id, string target, int? deadlineMs = null) =>
            WriteAsync(PoolFrameKind.Request, PoolProtocolJson.ToFrame(
                PoolFrameKind.Request,
                new PoolRequest(id, target, Json("null"), deadlineMs, null),
                PoolProtocolJson.Default.PoolRequest).Payload);

        public Task SendRawAsync(PoolFrameKind kind, string json) => WriteAsync(kind, Encoding.UTF8.GetBytes(json));

        public async Task<PoolRequest> ReadFrameAsync()
        {
            var frame = await ReadNextAsync(PoolFrameKind.Request);
            return PoolProtocolJson.FromFrame(frame, PoolProtocolJson.Default.PoolRequest);
        }

        public async Task ReadCancelAsync() => await ReadNextAsync(PoolFrameKind.Cancel);

        public async Task<PoolResponse> ReadResponseAsync()
        {
            var frame = await ReadNextAsync(PoolFrameKind.Response);
            return PoolProtocolJson.FromFrame(frame, PoolProtocolJson.Default.PoolResponse);
        }

        public async ValueTask DisposeAsync()
        {
            await shutdown.CancelAsync();
            if (run is not null)
            {
                await run.WaitAsync(HangGuard);
            }

            await Session.DisposeAsync().AsTask().WaitAsync(HangGuard);
            await streams.DisposeAsync();
            shutdown.Dispose();
        }

        private async Task WriteAsync(PoolFrameKind kind, ReadOnlyMemory<byte> payload) =>
            await PoolFrameCodec.WriteAsync(streams.BOutput, new PoolFrame(kind, payload), CancellationToken.None);

        private async Task<PoolFrame> ReadNextAsync(PoolFrameKind kind)
        {
            while (true)
            {
                var frame = await PoolFrameCodec.ReadAsync(streams.BInput, CancellationToken.None).AsTask().WaitAsync(HangGuard);
                if (frame is null)
                {
                    throw new InvalidOperationException("The session closed its output.");
                }

                if (frame.Value.Kind == kind)
                {
                    return frame.Value;
                }
            }
        }
    }
}
