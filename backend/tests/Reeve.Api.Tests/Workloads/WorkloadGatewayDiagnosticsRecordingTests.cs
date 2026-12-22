using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Api.Workloads;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Infrastructure.Cluster;
using Reeve.Workloads.Abstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Api.Tests.Workloads;

public sealed class WorkloadGatewayDiagnosticsRecordingTests
{
    private static readonly Guid RouteInstance = new("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid OtherInstance = new("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private sealed record Recorded(Guid InstanceId, WorkloadSessionAttemptState State, string? Detail, bool TokenVerified);

    private sealed class CapturingRecorder : IWorkloadSessionDiagnosticsRecorder
    {
        public List<Recorded> Attempts { get; } = new();
        public List<(Guid InstanceId, WorkloadSessionDisconnectCause Cause, string? Detail, bool TokenVerified)> Disconnects { get; } = new();

        public Task RecordAttemptAsync(Guid instanceId, WorkloadSessionAttemptState state, string? detail, CancellationToken cancellationToken, bool tokenVerified = false)
        {
            Attempts.Add(new Recorded(instanceId, state, detail, tokenVerified));
            return Task.CompletedTask;
        }

        public Task RecordDisconnectAsync(Guid instanceId, WorkloadSessionDisconnectCause cause, string? detail, CancellationToken cancellationToken, bool tokenVerified = false)
        {
            Disconnects.Add((instanceId, cause, detail, tokenVerified));
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingRecorder : IWorkloadSessionDiagnosticsRecorder
    {
        public Task RecordAttemptAsync(Guid instanceId, WorkloadSessionAttemptState state, string? detail, CancellationToken cancellationToken, bool tokenVerified = false)
            => throw new InvalidOperationException("boom");

        public Task RecordDisconnectAsync(Guid instanceId, WorkloadSessionDisconnectCause cause, string? detail, CancellationToken cancellationToken, bool tokenVerified = false)
            => throw new InvalidOperationException("boom");
    }

    private sealed class FakeWebSocketFeature : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;
        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) => throw new InvalidOperationException("no test reaches accept");
    }

    private static HttpContext BuildContext(
        IWorkloadSessionDiagnosticsRecorder? recorder,
        WorkloadTokenInfo? resolvedToken,
        string? authorizationHeader,
        Guid routeInstanceId)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        var rateLimiter = Substitute.For<IWorkloadHandshakeRateLimiter>();
        rateLimiter.TryAcquireAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
        services.AddSingleton(rateLimiter);

        var tokenService = Substitute.For<IWorkloadTokenService>();
        tokenService.ResolveAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(resolvedToken);
        services.AddSingleton(tokenService);

        if (recorder is not null)
        {
            services.AddSingleton(recorder);
        }

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Features.Set<IHttpWebSocketFeature>(new FakeWebSocketFeature());
        context.Request.RouteValues["instanceId"] = routeInstanceId.ToString();
        if (authorizationHeader is not null)
        {
            context.Request.Headers.Authorization = authorizationHeader;
        }

        context.Response.Body = new MemoryStream();
        return context;
    }

    private static WorkloadTokenInfo TokenBoundTo(Guid instanceId) =>
        new(Guid.NewGuid(), instanceId, "rwt_pre", DateTimeOffset.UtcNow, null, null, IsActive: true);

    [Fact]
    public async Task Missing_credential_records_an_unauthorized_bad_token_attempt()
    {
        var recorder = new CapturingRecorder();
        var context = BuildContext(recorder, resolvedToken: null, authorizationHeader: null, RouteInstance);

        await WorkloadGatewayEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        recorder.Attempts.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { InstanceId = RouteInstance, State = WorkloadSessionAttemptState.Unauthorized401BadToken });
    }

    [Fact]
    public async Task Invalid_token_records_an_unauthorized_bad_token_attempt()
    {
        var recorder = new CapturingRecorder();
        var context = BuildContext(recorder, resolvedToken: null, authorizationHeader: "Bearer rwt_bad", RouteInstance);

        await WorkloadGatewayEndpoint.HandleForTestAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        recorder.Attempts.Should().ContainSingle()
            .Which.State.Should().Be(WorkloadSessionAttemptState.Unauthorized401BadToken);
    }

    [Fact]
    public async Task Token_bound_to_a_different_instance_records_an_instance_id_mismatch_attempt()
    {
        var recorder = new CapturingRecorder();
        var context = BuildContext(recorder, resolvedToken: TokenBoundTo(OtherInstance), authorizationHeader: "Bearer rwt_ok", RouteInstance);

        await WorkloadGatewayEndpoint.HandleForTestAsync(context);

        recorder.Attempts.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { InstanceId = RouteInstance, State = WorkloadSessionAttemptState.InstanceIdMismatch409 });
    }

    [Fact]
    public async Task An_outcome_before_the_token_is_bound_to_the_route_is_not_marked_verified()
    {
        var missing = new CapturingRecorder();
        await WorkloadGatewayEndpoint.HandleForTestAsync(BuildContext(missing, resolvedToken: null, authorizationHeader: null, RouteInstance));
        var invalid = new CapturingRecorder();
        await WorkloadGatewayEndpoint.HandleForTestAsync(BuildContext(invalid, resolvedToken: null, authorizationHeader: "Bearer rwt_bad", RouteInstance));
        var mismatch = new CapturingRecorder();
        await WorkloadGatewayEndpoint.HandleForTestAsync(BuildContext(mismatch, resolvedToken: TokenBoundTo(OtherInstance), authorizationHeader: "Bearer rwt_ok", RouteInstance));

        new[] { missing, invalid, mismatch }.SelectMany(recorder => recorder.Attempts).Should().NotBeEmpty().And.OnlyContain(attempt => !attempt.TokenVerified,
            "the route id of a dial without a token bound to it is the caller's claim, so it must pass the known-id check");
    }

    [Fact]
    public async Task A_disconnect_of_a_session_the_token_opened_is_marked_verified()
    {
        var recorder = new CapturingRecorder();
        using var socket = new SessionFakeWebSocket();
        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateHeartbeat()));
        socket.FaultInboundWithWebSocketException();

        await RunSessionAsync(recorder, socket);

        recorder.Disconnects.Should().ContainSingle().Which.TokenVerified.Should().BeTrue();
    }

    [Fact]
    public async Task A_null_recorder_no_ops_and_the_handshake_still_returns_its_status()
    {
        var context = BuildContext(recorder: null, resolvedToken: null, authorizationHeader: null, RouteInstance);

        var act = async () => await WorkloadGatewayEndpoint.HandleForTestAsync(context);

        await act.Should().NotThrowAsync("an absent (optional) recorder no-ops");
        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public async Task A_throwing_recorder_never_breaks_the_handshake()
    {
        var context = BuildContext(new ThrowingRecorder(), resolvedToken: null, authorizationHeader: "Bearer rwt_bad", RouteInstance);

        var act = async () => await WorkloadGatewayEndpoint.HandleForTestAsync(context);

        await act.Should().NotThrowAsync("recording is best-effort — a recorder fault must never propagate into the handshake path");
        context.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized, "the handshake reached its verdict despite the recorder throwing");
    }

    [Fact]
    public async Task An_abrupt_transport_drop_records_a_transport_error_disconnect()
    {
        var recorder = new CapturingRecorder();
        using var socket = new SessionFakeWebSocket();
        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateHeartbeat()));
        socket.FaultInboundWithWebSocketException();

        await RunSessionAsync(recorder, socket);

        recorder.Disconnects.Should().ContainSingle()
            .Which.Cause.Should().Be(WorkloadSessionDisconnectCause.TransportError,
                "an abrupt WebSocketException is a transport-layer fault, not a clean client close");
    }

    [Fact]
    public async Task An_oversized_frame_records_a_protocol_error_disconnect()
    {
        var recorder = new CapturingRecorder();
        using var socket = new SessionFakeWebSocket();
        socket.EnqueueInbound(new string('x', (1024 * 1024) + 16));

        await RunSessionAsync(recorder, socket);

        recorder.Disconnects.Should().ContainSingle()
            .Which.Cause.Should().Be(WorkloadSessionDisconnectCause.ProtocolError,
                "an oversized / unparseable-or-protocol-violating frame close is a protocol error, not a clean client close");
    }

    [Fact]
    public async Task A_normal_client_close_still_records_client_closed()
    {
        var recorder = new CapturingRecorder();
        using var socket = new SessionFakeWebSocket();
        socket.EnqueueInbound(SessionProtocol.Serialize(SessionProtocol.CreateHeartbeat()));
        socket.CompleteInbound();

        await RunSessionAsync(recorder, socket);

        recorder.Disconnects.Should().ContainSingle()
            .Which.Cause.Should().Be(WorkloadSessionDisconnectCause.ClientClosed,
                "a normal peer/host-driven close remains ClientClosed (unchanged)");
    }

    [Fact]
    public async Task A_connection_closed_because_observation_replication_found_a_newer_session_records_superseded()
    {
        var recorder = new CapturingRecorder();
        using var socket = new SessionFakeWebSocket();
        var observations = ObservationFactory(close =>
        {
            var session = Substitute.For<IObservationSession>();
            session.RunAsync(Arg.Any<CancellationToken>()).Returns(_ => close("superseded by a newer session"));
            return Task.FromResult(session);
        });

        await RunSessionAsync(recorder, socket, observations: observations);

        recorder.Disconnects.Should().ContainSingle()
            .Which.Cause.Should().Be(WorkloadSessionDisconnectCause.Superseded, "the server closed the connection, not the client");
    }

    [Fact]
    public async Task A_connection_the_registry_supersedes_with_a_newer_session_records_superseded()
    {
        var recorder = new CapturingRecorder();
        using var socket = new SessionFakeWebSocket();

        await RunSessionAsync(recorder, socket, registry: new SupersedingRegistry());

        recorder.Disconnects.Should().ContainSingle()
            .Which.Cause.Should().Be(WorkloadSessionDisconnectCause.Superseded, "the registry closed it for a newer session");
    }

    private sealed class SupersedingRegistry : NoopSessionRegistry
    {
        private IWorkloadSessionHandle? _current;

        public override async ValueTask<WorkloadSessionInfo> RegisterAsync(IWorkloadSessionHandle handle, CancellationToken cancellationToken = default)
        {
            if (_current is { } current)
            {
                await current.CloseAsync("superseded by a newer session", WorkloadSessionDisconnectCause.Superseded, cancellationToken);
            }

            _current = handle;
            return handle.Info;
        }

        public override async ValueTask FlushPendingCommandsAsync(Guid instanceId, CancellationToken cancellationToken = default)
        {
            var newer = Substitute.For<IWorkloadSessionHandle>();
            newer.InstanceId.Returns(instanceId);
            var sessionId = Guid.NewGuid();
            newer.SessionId.Returns(sessionId);
            newer.Info.Returns(new WorkloadSessionInfo(instanceId, sessionId, "spec-hash", new ProtocolRange("1", "1"), "1.0.0", null,
                SessionNow, SessionNow));
            await RegisterAsync(newer, cancellationToken);
        }
    }

    [Fact]
    public async Task A_heartbeat_timeout_still_records_a_heartbeat_timeout_disconnect()
    {
        var recorder = new CapturingRecorder();
        using var socket = new SessionFakeWebSocket();
        var clock = new AdvancingClock(SessionNow, afterFirstReadOffset: TimeSpan.FromSeconds(120));
        var time = new PingClock();

        var session = RunSessionAsync(recorder, socket, clock, pingSeconds: 1, time: time);
        await time.PingArmed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        time.Advance(PingClock.Ping);
        await session.WaitAsync(TimeSpan.FromSeconds(30));

        recorder.Disconnects.Should().ContainSingle()
            .Which.Cause.Should().Be(WorkloadSessionDisconnectCause.HeartbeatTimeout,
                "a silent session past the liveness window is force-closed by the watchdog (unchanged)");
    }

    [Fact]
    public async Task A_token_revoked_while_the_HELLO_was_awaited_is_refused_before_it_displaces_the_live_session()
    {
        var recorder = new CapturingRecorder();
        using var socket = new SessionFakeWebSocket();
        socket.CompleteInbound();
        var registry = new RecordingRemovalRegistry();

        await RunSessionAsync(recorder, socket, registry: registry, revocation: TokenRevocation.WhileHelloAwaited);

        socket.SentFrames.Should().NotContain(f => f.Type == SessionFrameType.HelloAck);
        registry.Registered.Should().Be(0, "a parked socket on a revoked token must not replace the session registered for the instance");
        registry.Flushed.Should().Be(0);
        recorder.Attempts.Should().NotContain(a => a.State == WorkloadSessionAttemptState.SessionLive);
        recorder.Disconnects.Should().ContainSingle()
            .Which.Cause.Should().Be(WorkloadSessionDisconnectCause.ServerRevokedToken);
    }

    [Fact]
    public async Task A_token_revoked_during_registration_never_becomes_a_live_session()
    {
        var recorder = new CapturingRecorder();
        using var socket = new SessionFakeWebSocket();
        socket.CompleteInbound();
        var registry = new RecordingRemovalRegistry();

        await RunSessionAsync(recorder, socket, registry: registry, revocation: TokenRevocation.DuringRegistration);

        socket.SentFrames.Should().NotContain(f => f.Type == SessionFrameType.HelloAck,
            "a session whose token was revoked after the handshake resolve must never be acknowledged");
        registry.Registered.Should().Be(1, "the session registers first, so a revoke landing after the re-check still finds it");
        registry.Removed.Should().Be(1, "the refused session leaves the registry it was briefly in");
        registry.Flushed.Should().Be(0, "no queued command may reach a session on a revoked token");
        recorder.Attempts.Should().NotContain(a => a.State == WorkloadSessionAttemptState.SessionLive);
        recorder.Disconnects.Should().ContainSingle()
            .Which.Cause.Should().Be(WorkloadSessionDisconnectCause.ServerRevokedToken);
    }

    [Fact]
    public async Task A_token_still_active_after_registration_becomes_a_live_session()
    {
        var recorder = new CapturingRecorder();
        using var socket = new SessionFakeWebSocket();
        socket.CompleteInbound();
        var registry = new RecordingRemovalRegistry();

        await RunSessionAsync(recorder, socket, registry: registry);

        socket.SentFrames.Should().Contain(f => f.Type == SessionFrameType.HelloAck);
        registry.Flushed.Should().Be(1);
        recorder.Attempts.Should().Contain(a => a.State == WorkloadSessionAttemptState.SessionLive);
    }

    private enum TokenRevocation
    {
        None,
        WhileHelloAwaited,
        DuringRegistration,
    }

    private sealed class RecordingRemovalRegistry : NoopSessionRegistry
    {
        public int Registered { get; private set; }
        public int Removed { get; private set; }
        public int Flushed { get; private set; }

        public override ValueTask<WorkloadSessionInfo> RegisterAsync(IWorkloadSessionHandle handle, CancellationToken cancellationToken = default)
        {
            Registered++;
            return ValueTask.FromResult(handle.Info);
        }

        public override ValueTask<bool> RemoveAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default)
        {
            Removed++;
            return ValueTask.FromResult(true);
        }

        public override ValueTask FlushPendingCommandsAsync(Guid instanceId, CancellationToken cancellationToken = default)
        {
            Flushed++;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task The_durable_command_backlog_is_flushed_only_after_the_HELLO_ACK_is_on_the_wire()
    {
        var recorder = new CapturingRecorder();
        using var socket = new SessionFakeWebSocket();
        socket.CompleteInbound();

        var registry = new FlushOrderingRegistry(socket);
        await RunSessionAsync(recorder, socket, registry: registry);

        registry.FlushCalls.Should().Be(1, "every established session must flush its durable command backlog");
        registry.FramesAtRegister.Should().BeEmpty("registering must not push anything onto a socket that has not been acked yet");
        registry.FramesAtFlush.Should().Contain(SessionFrameType.HelloAck,
            "the ack must already be on the wire when the backlog is flushed, or the sidecar drops every flushed COMMAND for good");
    }

    private sealed class FlushOrderingRegistry : NoopSessionRegistry
    {
        private readonly SessionFakeWebSocket _socket;

        public FlushOrderingRegistry(SessionFakeWebSocket socket) => _socket = socket;

        public List<SessionFrameType> FramesAtRegister { get; } = new();
        public List<SessionFrameType> FramesAtFlush { get; } = new();
        public int FlushCalls { get; private set; }

        public override ValueTask<WorkloadSessionInfo> RegisterAsync(IWorkloadSessionHandle handle, CancellationToken cancellationToken = default)
        {
            FramesAtRegister.AddRange(_socket.SentFrames.Select(f => f.Type));
            return ValueTask.FromResult(handle.Info);
        }

        public override ValueTask FlushPendingCommandsAsync(Guid instanceId, CancellationToken cancellationToken = default)
        {
            FlushCalls++;
            FramesAtFlush.AddRange(_socket.SentFrames.Select(f => f.Type));
            return ValueTask.CompletedTask;
        }
    }

    private static readonly DateTimeOffset SessionNow = new(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);

    private const string SessionRawToken = "rwt_session";

    private static HelloFrame SessionHello() =>
        new(RouteInstance.ToString(), "1.0.0", "spec-hash", new ProtocolRange("1", "1"));

    private static async Task RunSessionAsync(
        IWorkloadSessionDiagnosticsRecorder recorder,
        SessionFakeWebSocket socket,
        AdvancingClock? clock = null,
        int pingSeconds = 3600,
        IWorkloadSessionRegistry? registry = null,
        IObservationSessionFactory? observations = null,
        TimeProvider? time = null,
        TokenRevocation revocation = TokenRevocation.None)
    {
        socket.PrependInbound(SessionProtocol.Serialize(SessionProtocol.CreateHello(SessionHello())));

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ISystemClock>(clock ?? new AdvancingClock(SessionNow));
        services.AddSingleton(registry ?? new NoopSessionRegistry());
        services.AddSingleton<IWorkloadSessionSink, NoopSessionSink>();
        services.AddSingleton<Reeve.Application.Generations.IConfigActionRunner>(new FakeConfigActionRunner());
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new WorkloadObservationReplicationOptions()));
        services.AddSingleton(time ?? TimeProvider.System);
        services.AddSingleton<IWorkloadRegistrationFence>(
            sp => new WorkloadRegistrationFence(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(observations ?? ObservationFactory(_ => Task.FromResult<IObservationSession>(NoObservationSession.Instance)));
        services.Configure<WorkloadGatewayOptions>(o => { });
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new WorkloadGatewayOptions { ServerPingSeconds = pingSeconds }));

        var rateLimiter = Substitute.For<IWorkloadHandshakeRateLimiter>();
        rateLimiter.TryAcquireAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
        services.AddSingleton(rateLimiter);
        services.AddSingleton(recorder);
        var tokenInfo = new WorkloadTokenInfo(Guid.NewGuid(), RouteInstance, "rwt_pre", SessionNow, null, null, IsActive: true);
        var tokens = Substitute.For<IWorkloadTokenService>();
        var resolve = tokens.ResolveAsync(SessionRawToken, Arg.Any<CancellationToken>());
        _ = revocation switch
        {
            TokenRevocation.WhileHelloAwaited => resolve.Returns((WorkloadTokenInfo?)null),
            TokenRevocation.DuringRegistration => resolve.Returns(tokenInfo, (WorkloadTokenInfo?)null),
            _ => resolve.Returns(tokenInfo),
        };
        services.AddSingleton(tokens);

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await WorkloadGatewayEndpoint.RunSessionForTestAsync(context, socket, RouteInstance, SessionRawToken, tokenInfo, source: "test", cts.Token);
    }

    private static IObservationSessionFactory ObservationFactory(Func<Func<string, Task>, Task<IObservationSession>> create)
    {
        var observations = Substitute.For<IObservationSessionFactory>();
        observations.ReserveAsync(default, default, default, default).ReturnsForAnyArgs(call =>
            Task.FromResult(new ObservationRegistration(call.ArgAt<Guid>(0), call.ArgAt<Guid>(1), call.ArgAt<long>(2), null)));
        observations.CreateAsync(default!, default!, default!, default)
            .ReturnsForAnyArgs(call => create(call.ArgAt<Func<string, Task>>(2)));
        return observations;
    }

    private sealed class PingClock : FakeTimeProvider
    {
        public static readonly TimeSpan Ping = TimeSpan.FromSeconds(1);

        public TaskCompletionSource PingArmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == Ping)
            {
                PingArmed.TrySetResult();
            }

            return timer;
        }
    }

    private sealed class AdvancingClock : ISystemClock
    {
        private readonly DateTimeOffset _baseline;
        private readonly TimeSpan _afterFirstReadOffset;
        private int _reads;

        public AdvancingClock(DateTimeOffset now, TimeSpan? afterFirstReadOffset = null)
        {
            _baseline = now;
            _afterFirstReadOffset = afterFirstReadOffset ?? TimeSpan.Zero;
        }

        public DateTimeOffset UtcNow =>
            Interlocked.Increment(ref _reads) == 1 ? _baseline : _baseline + _afterFirstReadOffset;
    }

    private sealed class NoopSessionSink : IWorkloadSessionSink
    {
        public ValueTask OnSnapshotAsync(Guid instanceId, SnapshotPayloadEnvelope snapshot, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask OnDeviceStateAsync(Guid instanceId, DeviceStateMessage state, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask OnDiscoveredDeviceAsync(Guid instanceId, DiscoveredDeviceMessage discovered, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask OnHealthAsync(Guid instanceId, AdapterHealthMessage health, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask OnCommandResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private class NoopSessionRegistry : IWorkloadSessionRegistry
    {
        public virtual ValueTask FlushPendingCommandsAsync(Guid instanceId, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public event Action<WorkloadSessionInfo>? LocalSessionOpened { add { } remove { } }
        public event Action<WorkloadSessionInfo>? LocalSessionClosed { add { } remove { } }
        public ValueTask<AdapterSessionLocation> LocateAsync(Guid instanceId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<AdapterSessionLocation>(new AdapterSessionLocation.Nowhere());
        public ValueTask<bool> IsOnlineAsync(Guid instanceId, CancellationToken cancellationToken = default) => ValueTask.FromResult(false);
        public ValueTask<WorkloadSessionInfo?> GetSessionAsync(Guid instanceId, CancellationToken cancellationToken = default) => ValueTask.FromResult<WorkloadSessionInfo?>(null);
        public ValueTask<IReadOnlyList<WorkloadSessionInfo>> GetAllAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<WorkloadSessionInfo>>(Array.Empty<WorkloadSessionInfo>());
        public virtual ValueTask<WorkloadSessionInfo> RegisterAsync(IWorkloadSessionHandle handle, CancellationToken cancellationToken = default) => ValueTask.FromResult(handle.Info);
        public ValueTask TouchAsync(Guid instanceId, Guid sessionId, DateTimeOffset activityUtc, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public virtual ValueTask<bool> RemoveAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
        public ValueTask<WorkloadCommandDispatch> SendCommandAsync(Guid instanceId, AdapterCommand command, CancellationToken cancellationToken = default) => ValueTask.FromResult(WorkloadCommandDispatch.NoSession);
        public ValueTask<WorkloadCommandAwaitOutcome> SendCommandAndAwaitAsync(Guid instanceId, AdapterCommand command, TimeSpan timeout, CancellationToken cancellationToken = default) => ValueTask.FromResult(WorkloadCommandAwaitOutcome.NoSession);
        public ValueTask<bool> SendFrameAsync(Guid instanceId, SessionEnvelope envelope, CancellationToken cancellationToken = default) => ValueTask.FromResult(false);
        public ValueTask<WorkloadSessionLocality> GetLocalityAsync(Guid instanceId, CancellationToken cancellationToken = default) => ValueTask.FromResult(WorkloadSessionLocality.NoSession);
    }

    private sealed class SessionFakeWebSocket : WebSocket
    {
        private readonly Channel<Func<ArraySegment<byte>, WebSocketReceiveResult>> _inbound =
            Channel.CreateUnbounded<Func<ArraySegment<byte>, WebSocketReceiveResult>>();
        private readonly List<byte[]> _prepend = new();

        public List<SessionEnvelope> SentFrames { get; } = new();

        public void EnqueueInbound(string frameJson)
        {
            var bytes = Encoding.UTF8.GetBytes(frameJson);
            var offset = 0;
            do
            {
                var chunkStart = offset;
                var length = Math.Min(bytes.Length - chunkStart, ChunkSize);
                offset += length;
                var endOfMessage = offset >= bytes.Length;
                _inbound.Writer.TryWrite(buffer =>
                {
                    var count = Math.Min(length, buffer.Count);
                    Array.Copy(bytes, chunkStart, buffer.Array!, buffer.Offset, count);
                    return new WebSocketReceiveResult(count, WebSocketMessageType.Text, endOfMessage);
                });
            }
            while (offset < bytes.Length);
        }

        public void PrependInbound(string frameJson) => _prepend.Add(Encoding.UTF8.GetBytes(frameJson));

        public void CompleteInbound() =>
            _inbound.Writer.TryWrite(_ => new WebSocketReceiveResult(0, WebSocketMessageType.Close, endOfMessage: true));

        public void FaultInboundWithWebSocketException() =>
            _inbound.Writer.TryWrite(_ => throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely));

        private const int ChunkSize = 8192;

        private static WebSocketReceiveResult CopyFrame(byte[] frame, ArraySegment<byte> buffer)
        {
            var count = Math.Min(frame.Length, buffer.Count);
            Array.Copy(frame, 0, buffer.Array!, buffer.Offset, count);
            var endOfMessage = count == frame.Length;
            return new WebSocketReceiveResult(count, WebSocketMessageType.Text, endOfMessage);
        }

        public override WebSocketCloseStatus? CloseStatus { get; }
        public override string? CloseStatusDescription { get; }
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol { get; }
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (_prepend.Count > 0)
            {
                var frame = _prepend[0];
                _prepend.RemoveAt(0);
                return CopyFrame(frame, buffer);
            }

            var produce = await _inbound.Reader.ReadAsync(cancellationToken);
            return produce(buffer);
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
