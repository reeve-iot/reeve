using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Api.Workloads;
using Reeve.Application.Abstractions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Api.Tests.Workloads;

public sealed class WorkloadGatewayConnectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Instance = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private static HelloFrame Hello() => new(Instance.ToString(), "1.0.0", "spec-hash", new ProtocolRange("1", "1"));

    private static WorkloadGatewayConnection NewConnection(
        FakeWebSocket socket, IWorkloadSessionSink sink, DateTimeOffset? expiry = null, TimeProvider? time = null)
        => new(socket, Instance, Guid.NewGuid(), Hello(), Now, expiry, sink, NoObservationSession.Instance, new FakeConfigActionRunner(), time ?? new FakeTimeProvider(), NullLogger.Instance);

    [Fact]
    public void LastActivityUtc_is_initialized_to_the_connect_time()
    {
        using var socket = new FakeWebSocket();
        var connection = NewConnection(socket, new RecordingSink());

        connection.LastActivityUtc.Should().Be(Now, "HELLO is inbound activity — the watchdog must not see MinValue on the first tick");
        HeartbeatPolicy.IsTimedOut(connection.LastActivityUtc, Now.AddSeconds(30), connection.HeartbeatSeconds)
            .Should().BeFalse("a freshly-connected, briefly-silent session must stay open");
    }

    [Fact]
    public async Task Receive_loop_reports_a_heartbeat_frame_as_activity()
    {
        using var socket = new FakeWebSocket();
        var connection = NewConnection(socket, new RecordingSink());
        var touches = new List<DateTimeOffset>();

        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateHeartbeat()));
        socket.CompleteInbound();

        await connection.ReceiveLoopAsync(
            () => Now.AddSeconds(5),
            activity => { touches.Add(activity); return Task.CompletedTask; },
            CancellationToken.None);

        touches.Should().ContainSingle().Which.Should().Be(Now.AddSeconds(5),
            "an inbound heartbeat must advance cluster presence liveness via the touch callback");
        connection.LastActivityUtc.Should().Be(Now.AddSeconds(5));
    }

    [Fact]
    public async Task A_throwing_sink_does_not_tear_down_the_session()
    {
        using var socket = new FakeWebSocket();
        var connection = NewConnection(socket, new ThrowingSink());

        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateSnapshot(new SnapshotPayload([], []))));
        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateHeartbeat()));
        socket.CompleteInbound();

        var activityCount = 0;
        await connection.ReceiveLoopAsync(() => Now, _ => { activityCount++; return Task.CompletedTask; }, CancellationToken.None);

        activityCount.Should().BeGreaterThanOrEqualTo(1, "the loop kept reading after the sink threw");
        socket.SentFrames.Should().Contain(f => f.Type == SessionFrameType.Ack);
    }

    [Fact]
    public async Task A_mid_session_hello_sends_an_unexpected_hello_error_and_keeps_the_session_open()
    {
        using var socket = new FakeWebSocket();
        var connection = NewConnection(socket, new RecordingSink());

        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateHello(Hello())));
        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateSnapshot(new SnapshotPayload([], []))));
        socket.CompleteInbound();

        await connection.ReceiveLoopAsync(() => Now, _ => Task.CompletedTask, CancellationToken.None);

        socket.SentFrames.Should().Contain(f => f.Type == SessionFrameType.Error,
            "a mid-session HELLO must be answered with an unexpected_hello ERROR frame (mock parity, M-hello)");
        var error = socket.SentFrames.First(f => f.Type == SessionFrameType.Error);
        SessionProtocol.TryReadPayload<ErrorFrame>(error).Payload!.Code.Should().Be("unexpected_hello");
        socket.SentFrames.Should().Contain(f => f.Type == SessionFrameType.Ack, "the session stayed open and acked the frame after the HELLO");
        connection.IsClosed.Should().BeFalse("a mid-session HELLO must NOT close the healthy session (M-hello)");
    }

    [Fact]
    public async Task A_downstream_dataKind_DATA_frame_routes_to_the_generic_OnDataAsync_hook()
    {
        using var socket = new FakeWebSocket();
        var sink = new RecordingSink();
        var connection = NewConnection(socket, sink);

        var frame = SessionProtocol.CreateData(new { correlationId = "c1" }, "matterBridgeCanonicalCommand");
        socket.EnqueueInbound(SessionProtocol.Serialize(frame));
        socket.CompleteInbound();

        await connection.ReceiveLoopAsync(() => Now, _ => Task.CompletedTask, CancellationToken.None);

        sink.DataFrames.Should().ContainSingle()
            .Which.DataKind.Should().Be("matterBridgeCanonicalCommand");
        socket.SentFrames.Should().Contain(f => f.Type == SessionFrameType.Ack);
    }

    [Fact]
    public async Task ClosingToken_stays_readable_and_cancelled_after_dispose()
    {
        using var socket = new FakeWebSocket();
        var connection = NewConnection(socket, new RecordingSink());

        await connection.DisposeAsync();

        var read = () => connection.ClosingToken.IsCancellationRequested;
        read.Should().NotThrow().Which.Should().BeTrue("a registry reading the token of a session disposed after a send must see it closed");
    }

    [Fact]
    public void IsTokenExpired_is_false_before_expiry_and_true_after()
    {
        using var socket = new FakeWebSocket();
        var connection = NewConnection(socket, new RecordingSink(), expiry: Now.AddMinutes(5));

        connection.IsTokenExpired(Now.AddMinutes(4)).Should().BeFalse("before expiry the token still authorizes the session");
        connection.IsTokenExpired(Now.AddMinutes(5)).Should().BeTrue("at/after expiry the token no longer authorizes the session");
        connection.IsTokenExpired(Now.AddMinutes(6)).Should().BeTrue();
    }

    [Fact]
    public void IsTokenExpired_is_always_false_when_no_expiry_was_captured()
    {
        using var socket = new FakeWebSocket();
        var connection = NewConnection(socket, new RecordingSink(), expiry: null);

        connection.IsTokenExpired(Now.AddYears(10)).Should().BeFalse("a session with no captured token expiry is never expiry-closed");
    }

    [Fact]
    public async Task Heartbeat_watchdog_force_closes_a_session_past_token_expiry_even_while_heartbeats_arrive()
    {
        using var socket = new FakeWebSocket();
        var connection = NewConnection(socket, new RecordingSink(), expiry: Now.AddSeconds(1));
        var clock = new StepClock(Now);
        var options = new WorkloadGatewayOptions { ServerPingSeconds = 1 };

        connection.MarkActivityForTest(Now.AddSeconds(2));
        clock.SetNow(Now.AddSeconds(2));

        var time = new FakeTimeProvider();
        var watchdog = WorkloadGatewayEndpoint.RunHeartbeatForTestAsync(connection, clock, options, time, _ => Task.CompletedTask, CancellationToken.None);
        time.Advance(options.ServerPingInterval);
        await watchdog.WaitAsync(TimeSpan.FromSeconds(30));

        connection.IsClosed.Should().BeTrue("the watchdog must force-close a session whose token has expired (I-expiry1r)");
        socket.SentFrames.Should().NotContain(f => f.Type == SessionFrameType.Heartbeat,
            "expiry is detected before the ping is sent on the expired tick");
    }

    [Fact]
    public async Task A_dispatch_longer_than_the_liveness_window_keeps_the_session_and_its_presence_alive()
    {
        using var socket = new FakeWebSocket();
        var sink = new BlockingSnapshotSink();
        var connection = NewConnection(socket, sink);
        var clock = new StepClock(Now);
        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateSnapshot(new SnapshotPayload([], []))));
        var receive = connection.ReceiveLoopAsync(() => clock.UtcNow, _ => Task.CompletedTask, CancellationToken.None);
        await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var stalled = Now + HeartbeatPolicy.LivenessTimeout(connection.HeartbeatSeconds) + TimeSpan.FromSeconds(30);
        clock.SetNow(stalled);
        var touched = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new FakeTimeProvider();
        using var stop = new CancellationTokenSource();
        var watchdog = WorkloadGatewayEndpoint.RunHeartbeatForTestAsync(
            connection, clock, new WorkloadGatewayOptions { ServerPingSeconds = 1 }, time,
            activity => { touched.TrySetResult(activity); return Task.CompletedTask; }, stop.Token);
        time.Advance(TimeSpan.FromSeconds(1));

        (await touched.Task.WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(stalled,
            "while the server's own dispatch runs, the watchdog refreshes presence instead of judging the peer silent");
        connection.IsClosed.Should().BeFalse("time spent inside the server's dispatch is not peer silence");

        sink.Release.TrySetResult();
        socket.CompleteInbound();
        await receive.WaitAsync(TimeSpan.FromSeconds(30));
        stop.Cancel();
        (await watchdog.WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(WorkloadSessionDisconnectCause.None);

        connection.LastActivityUtc.Should().Be(stalled, "the liveness clock restarts when the dispatch returns");
        HeartbeatPolicy.IsTimedOut(connection.LastActivityUtc, stalled.AddSeconds(30), connection.HeartbeatSeconds)
            .Should().BeFalse();
    }

    [Fact]
    public async Task A_dispatch_that_never_returns_closes_the_session_as_stalled_at_the_bound()
    {
        using var socket = new FakeWebSocket();
        var sink = new BlockingSnapshotSink();
        var time = new FakeTimeProvider();
        var connection = NewConnection(socket, sink, time: time);
        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateSnapshot(new SnapshotPayload([], []))));
        var receive = connection.ReceiveLoopAsync(() => Now, _ => Task.CompletedTask, CancellationToken.None);
        await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        time.Advance(HeartbeatPolicy.StalledDispatchTimeout(connection.HeartbeatSeconds) - TimeSpan.FromSeconds(1));
        var stillDispatching = connection.IsDispatching && !connection.IsClosed;
        time.Advance(TimeSpan.FromSeconds(1));
        await receive.WaitAsync(TimeSpan.FromSeconds(30));

        stillDispatching.Should().BeTrue("a long dispatch inside the bound keeps the session");
        connection.IsClosed.Should().BeTrue();
        connection.ServerCloseCause.Should().Be(WorkloadSessionDisconnectCause.DispatchStalled);
        connection.IsDispatching.Should().BeFalse();
        sink.Release.Task.IsCompleted.Should().BeFalse("the stalled sink call is abandoned, not awaited");
    }

    [Fact]
    public async Task A_closed_session_stops_waiting_on_a_sink_call_that_ignores_cancellation_at_the_stall_bound()
    {
        using var socket = new FakeWebSocket();
        var sink = new BlockingSnapshotSink();
        var time = new FakeTimeProvider();
        var connection = NewConnection(socket, sink, time: time);
        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateSnapshot(new SnapshotPayload([], []))));
        var receive = connection.ReceiveLoopAsync(() => Now, _ => Task.CompletedTask, CancellationToken.None);
        await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await connection.CloseAsync("token expired", CancellationToken.None);
        time.Advance(HeartbeatPolicy.StalledDispatchTimeout(connection.HeartbeatSeconds));
        await receive.WaitAsync(TimeSpan.FromSeconds(30));

        connection.IsDispatching.Should().BeFalse();
        connection.ServerCloseCause.Should().BeNull("the session closed for its own reason before the dispatch stalled");
    }

    [Fact]
    public async Task An_abandoned_dispatch_keeps_its_observation_lease_and_outcome_until_the_sink_call_returns()
    {
        using var socket = new FakeWebSocket();
        var sink = new BlockingSnapshotSink();
        var time = new FakeTimeProvider();
        var lease = Substitute.For<IDisposable>();
        var observation = Substitute.For<IObservationSession>();
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        observation.When(o => o.Completed(Arg.Any<long>())).Do(_ => settled.TrySetResult());
        observation.Assign(default!, default).ReturnsForAnyArgs(7L);
        observation.TryBufferAsync(default!, default, default!).ReturnsForAnyArgs(new ValueTask<bool>(false));
        observation.EnterDispatchAsync(default).ReturnsForAnyArgs(new ValueTask<IDisposable>(lease));
        var connection = new WorkloadGatewayConnection(
            socket, Instance, Guid.NewGuid(), Hello(), Now, null, sink, observation, new FakeConfigActionRunner(), time, NullLogger.Instance);
        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateSnapshot(new SnapshotPayload([], []))));
        var receive = connection.ReceiveLoopAsync(() => Now, _ => Task.CompletedTask, CancellationToken.None);
        await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        time.Advance(HeartbeatPolicy.StalledDispatchTimeout(connection.HeartbeatSeconds));
        await receive.WaitAsync(TimeSpan.FromSeconds(30));
        var settledWhileStalled = observation.ReceivedCalls()
            .Any(call => call.GetMethodInfo().Name is nameof(IObservationSession.Completed) or nameof(IObservationSession.Abandoned));
        var releasedWhileStalled = lease.ReceivedCalls().Any();
        sink.Release.TrySetResult();
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(30));

        connection.IsClosed.Should().BeTrue();
        settledWhileStalled.Should().BeFalse();
        releasedWhileStalled.Should().BeFalse("a reconnected session must not dispatch beside the stalled call");
        observation.Received(1).Completed(7L);
        lease.Received(1).Dispose();
        observation.DidNotReceive().Abandoned(Arg.Any<long>());
    }

    [Fact]
    public async Task A_silent_peer_is_still_closed_when_nothing_is_being_dispatched()
    {
        using var socket = new FakeWebSocket();
        var connection = NewConnection(socket, new RecordingSink());
        var clock = new StepClock(Now + HeartbeatPolicy.LivenessTimeout(connection.HeartbeatSeconds) + TimeSpan.FromSeconds(1));
        var time = new FakeTimeProvider();
        var touches = 0;

        var watchdog = WorkloadGatewayEndpoint.RunHeartbeatForTestAsync(
            connection, clock, new WorkloadGatewayOptions { ServerPingSeconds = 1 }, time,
            _ => { touches++; return Task.CompletedTask; }, CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(1));

        (await watchdog.WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(WorkloadSessionDisconnectCause.HeartbeatTimeout);
        touches.Should().Be(0);
    }

    private sealed class BlockingSnapshotSink : IWorkloadSessionSink
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask OnSnapshotAsync(Guid instanceId, SnapshotPayloadEnvelope snapshot, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await Release.Task;
        }

        public ValueTask OnDeviceStateAsync(Guid instanceId, DeviceStateMessage state, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask OnDiscoveredDeviceAsync(Guid instanceId, DiscoveredDeviceMessage discovered, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask OnHealthAsync(Guid instanceId, AdapterHealthMessage health, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask OnCommandResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private sealed class StepClock(DateTimeOffset now) : ISystemClock
    {
        private DateTimeOffset _now = now;
        public DateTimeOffset UtcNow => _now;
        public void SetNow(DateTimeOffset value) => _now = value;
    }

    private sealed class RecordingSink : IWorkloadSessionSink
    {
        public List<SessionEnvelope> DataFrames { get; } = new();
        public ValueTask OnSnapshotAsync(Guid instanceId, SnapshotPayloadEnvelope snapshot, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask OnDeviceStateAsync(Guid instanceId, DeviceStateMessage state, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask OnDiscoveredDeviceAsync(Guid instanceId, DiscoveredDeviceMessage discovered, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask OnHealthAsync(Guid instanceId, AdapterHealthMessage health, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask OnCommandResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask OnDataAsync(Guid instanceId, SessionEnvelope envelope, CancellationToken ct = default)
        {
            DataFrames.Add(envelope);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingSink : IWorkloadSessionSink
    {
        public ValueTask OnSnapshotAsync(Guid instanceId, SnapshotPayloadEnvelope snapshot, CancellationToken ct = default) => throw new InvalidOperationException("boom");
        public ValueTask OnDeviceStateAsync(Guid instanceId, DeviceStateMessage state, CancellationToken ct = default) => throw new InvalidOperationException("boom");
        public ValueTask OnDiscoveredDeviceAsync(Guid instanceId, DiscoveredDeviceMessage discovered, CancellationToken ct = default) => throw new InvalidOperationException("boom");
        public ValueTask OnHealthAsync(Guid instanceId, AdapterHealthMessage health, CancellationToken ct = default) => throw new InvalidOperationException("boom");
        public ValueTask OnCommandResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken ct = default) => throw new InvalidOperationException("boom");
    }

    private sealed class FakeWebSocket : WebSocket
    {
        private readonly Channel<byte[]?> _inbound = Channel.CreateUnbounded<byte[]?>();
        public List<SessionEnvelope> SentFrames { get; } = new();

        public void EnqueueInbound(string frameJson) => _inbound.Writer.TryWrite(Encoding.UTF8.GetBytes(frameJson));
        public void CompleteInbound() => _inbound.Writer.TryWrite(null);

        public override WebSocketCloseStatus? CloseStatus { get; }
        public override string? CloseStatusDescription { get; }
        public override WebSocketState State { get; } = WebSocketState.Open;
        public override string? SubProtocol { get; }
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var frame = await _inbound.Reader.ReadAsync(cancellationToken);
            if (frame is null)
            {
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }

            var count = Math.Min(frame.Length, buffer.Count);
            Array.Copy(frame, 0, buffer.Array!, buffer.Offset, count);
            return new WebSocketReceiveResult(count, WebSocketMessageType.Text, endOfMessage: true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var json = Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count);
            var parsed = SessionProtocol.Parse(json);
            if (parsed is { IsSuccess: true, Envelope: { } envelope })
            {
                lock (SentFrames)
                {
                    SentFrames.Add(envelope);
                }
            }

            return Task.CompletedTask;
        }
    }
}
