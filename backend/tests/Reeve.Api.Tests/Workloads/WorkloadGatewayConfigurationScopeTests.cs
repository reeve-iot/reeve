using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Api.Workloads;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Api.Tests.Workloads;

public sealed class WorkloadGatewayConfigurationScopeTests
{
    private const string StateType = "gateway-scope-state";
    private const string Unscoped = "unscoped";

    private static readonly DateTimeOffset Now = new(2026, 11, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Instance = new("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly FakeGenerationStore store = new();
    private readonly AmbientClusterScopes scopes = new();
    private readonly PinningGenerations generations;

    public WorkloadGatewayConfigurationScopeTests()
    {
        generations = new PinningGenerations(store, scopes);
        store.Publish((StateType, "before"));
    }

    [Fact]
    public async Task A_frame_is_handled_under_a_fresh_pin_and_sees_a_change_made_after_the_socket_opened()
    {
        var sink = new ProbeSink(ObservedState);
        await using var session = await OpenSessionAsync(sink, new ConfigActionRunner(scopes, generations));

        store.Publish((StateType, "after"));
        session.Socket.Send(StateFrame().Frame);

        (await sink.State.Task.WaitAsync(Bound)).Should().Be("after");
    }

    [Fact]
    public async Task The_session_loops_carry_no_scope_of_the_request_that_opened_the_socket()
    {
        var probe = new ScopeProbeRunner(scopes, new ConfigActionRunner(scopes, generations));
        await using var session = await OpenSessionAsync(new ProbeSink(ObservedState), probe);

        session.Socket.Send(StateFrame().Frame);

        (await probe.ScopeAtCall.Task.WaitAsync(Bound)).Should().BeFalse();
    }

    [Fact]
    public async Task A_command_response_is_dispatched_while_the_replica_does_not_serve()
    {
        var runner = new FakeConfigActionRunner { Serves = false };
        var sink = new ProbeSink(ObservedState);
        await using var session = await OpenSessionAsync(sink, runner);

        session.Socket.Send(CommandResponseFrame());

        await sink.CommandResponse.Task.WaitAsync(Bound);
        runner.Skipped.Should().Be(0);
    }

    [Fact]
    public async Task A_frame_the_replica_does_not_serve_ends_the_session_recorded_as_a_transport_error_with_the_close_reason()
    {
        var runner = new FakeConfigActionRunner { Serves = false };
        var sink = new ProbeSink(ObservedState);
        await using var session = await OpenSessionAsync(sink, runner);

        session.Socket.Send(StateFrame().Frame);

        var recorded = await session.Disconnect.Task.WaitAsync(Bound);
        await session.Completion.WaitAsync(Bound);
        recorded.Should().Be(WorkloadSessionDisconnectCause.TransportError);
        session.Socket.CloseDescription.Should().Be("replica not serving");
        sink.State.Task.IsCompleted.Should().BeFalse();
        runner.Skipped.Should().Be(1);
    }

    [Fact]
    public async Task A_frame_the_replica_does_not_serve_is_reported_to_the_observation_as_abandoned_and_never_completed()
    {
        var runner = new FakeConfigActionRunner { Serves = false };
        var observation = new SettlementRecorder();
        await using var session = await OpenSessionAsync(new ProbeSink(ObservedState), runner, observation);

        session.Socket.Send(StateFrame().Frame);

        (await observation.Abandoned.Task.WaitAsync(Bound)).Should().Be(1);
        await session.Completion.WaitAsync(Bound);
        observation.CompletedFrames.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_frame_is_abandoned_in_the_observation_before_the_session_close_begins()
    {
        var runner = new FakeConfigActionRunner { Serves = false };
        var observation = new SettlementRecorder();
        var socket = new GatewaySocket(HelloFrame());
        socket.CloseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        socket.AbandonedAtClose = () => observation.Abandoned.Task.IsCompleted;
        await using var session = await OpenSessionAsync(new ProbeSink(ObservedState), runner, observation, socket);

        session.Socket.Send(StateFrame().Frame);

        try
        {
            (await socket.CloseEntered.Task.WaitAsync(Bound)).Should().BeTrue();
        }
        finally
        {
            socket.CloseGate.TrySetResult();
        }
    }

    [Fact]
    public async Task A_refused_frame_ends_the_session_although_the_peer_never_answers_the_close()
    {
        var runner = new FakeConfigActionRunner { Serves = false };
        var socket = new GatewaySocket(HelloFrame())
        {
            PeerCloseReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        await using var session = await OpenSessionAsync(new ProbeSink(ObservedState), runner, null, socket);

        try
        {
            session.Socket.Send(StateFrame().Frame);

            (await session.Disconnect.Task.WaitAsync(Bound)).Should().Be(WorkloadSessionDisconnectCause.TransportError);
            await session.Completion.WaitAsync(Bound);
        }
        finally
        {
            socket.PeerCloseReply.TrySetResult();
        }
    }

    private string ObservedState() =>
        scopes.Current is null ? Unscoped : (string)generations.TryPin()!.Get(StateType);

    private static (string Frame, string MessageId) StateFrame()
    {
        var envelope = SessionProtocol.CreateData(new DeviceStateMessage("dev", new Dictionary<string, object> { ["on"] = true }));
        return (SessionProtocol.Serialize(envelope), envelope.MessageId);
    }

    private static string CommandResponseFrame() =>
        SessionProtocol.Serialize(SessionProtocol.CreateCommandResponse(new AdapterCommandResponse(Guid.NewGuid(), true)));

    private static string HelloFrame() =>
        SessionProtocol.Serialize(SessionProtocol.CreateHello(
            new HelloFrame(Instance.ToString(), "1.0.0", "spec-hash", new ProtocolRange("1", "1"))));

    private async Task<OpenSession> OpenSessionAsync(
        IWorkloadSessionSink sink, IConfigActionRunner runner, IObservationSession? observation = null, GatewaySocket? gatewaySocket = null)
    {
        var socket = gatewaySocket ?? new GatewaySocket(HelloFrame());
        var tokenInfo = new WorkloadTokenInfo(Guid.NewGuid(), Instance, "rwt_pre", Now, null, null, IsActive: true);
        var disconnect = new DisconnectRecorder();
        var context = new DefaultHttpContext { RequestServices = Services(sink, runner, tokenInfo, disconnect, observation ?? NoObservationSession.Instance) };

        Task completion;
        using (scopes.BeginUnitOfWork())
        {
            generations.TryPin();
            completion = WorkloadGatewayEndpoint.RunSessionForTestAsync(
                context, socket, Instance, "rwt_test", tokenInfo, source: "test", CancellationToken.None);
        }

        await socket.HelloAcknowledged.Task.WaitAsync(Bound);
        return new OpenSession(socket, completion, disconnect.Cause);
    }

    private static ServiceProvider Services(
        IWorkloadSessionSink sink, IConfigActionRunner runner, WorkloadTokenInfo tokenInfo, IWorkloadSessionDiagnosticsRecorder recorder,
        IObservationSession observation)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        services.AddSingleton(clock);
        services.AddSingleton(Substitute.For<IWorkloadSessionRegistry>());
        services.AddSingleton(sink);
        services.AddSingleton(runner);
        services.AddSingleton(recorder);
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new WorkloadObservationReplicationOptions()));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new WorkloadGatewayOptions { ServerPingSeconds = 3600 }));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IWorkloadRegistrationFence>(
            sp => new WorkloadRegistrationFence(sp.GetRequiredService<TimeProvider>()));
        var observations = Substitute.For<IObservationSessionFactory>();
        observations.ReserveAsync(default, default, default, default).ReturnsForAnyArgs(call =>
            Task.FromResult(new ObservationRegistration(call.ArgAt<Guid>(0), call.ArgAt<Guid>(1), call.ArgAt<long>(2), null)));
        observations.CreateAsync(default!, default!, default!, default)
            .ReturnsForAnyArgs(Task.FromResult(observation));
        services.AddSingleton(observations);
        var rateLimiter = Substitute.For<IWorkloadHandshakeRateLimiter>();
        rateLimiter.TryAcquireAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
        services.AddSingleton(rateLimiter);
        var tokens = Substitute.For<IWorkloadTokenService>();
        tokens.ResolveAsync("rwt_test", Arg.Any<CancellationToken>()).Returns(tokenInfo);
        services.AddSingleton(tokens);
        return services.BuildServiceProvider();
    }

    private sealed class OpenSession(GatewaySocket socket, Task completion, TaskCompletionSource<WorkloadSessionDisconnectCause> disconnect) : IAsyncDisposable
    {
        public TaskCompletionSource<WorkloadSessionDisconnectCause> Disconnect => disconnect;

        public GatewaySocket Socket => socket;

        public Task Completion => completion;

        public async ValueTask DisposeAsync()
        {
            socket.Close();
            await completion.WaitAsync(Bound);
        }
    }

    private sealed class SettlementRecorder : IObservationSession
    {
        private readonly ConcurrentQueue<long> completed = new();
        private long assigned;

        public TaskCompletionSource<long> Abandoned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyCollection<long> CompletedFrames => [.. completed];

        public long Assign(SessionEnvelope envelope, DateTimeOffset receivedAtUtc) => Interlocked.Increment(ref assigned);

        void IObservationSession.Completed(long q) => completed.Enqueue(q);

        void IObservationSession.Abandoned(long q) => Abandoned.TrySetResult(q);

        public ValueTask<IDisposable> EnterDispatchAsync(CancellationToken ct) => NoObservationSession.Instance.EnterDispatchAsync(ct);

        public ValueTask<bool> TryBufferAsync(SessionEnvelope envelope, long q, Func<Task> dispatch) => new(false);

        public (long Q, StreamId? ResumeId) CheckpointPosition() => (0, null);

        public Task CheckpointNowAsync(CancellationToken ct) => Task.CompletedTask;

        public Task RunAsync(CancellationToken ct) => Task.CompletedTask;

        public Task CloseAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DisconnectRecorder : IWorkloadSessionDiagnosticsRecorder
    {
        public TaskCompletionSource<WorkloadSessionDisconnectCause> Cause { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RecordAttemptAsync(Guid instanceId, WorkloadSessionAttemptState state, string? detail, CancellationToken cancellationToken, bool tokenVerified = false) =>
            Task.CompletedTask;

        public Task RecordDisconnectAsync(Guid instanceId, WorkloadSessionDisconnectCause cause, string? detail, CancellationToken cancellationToken, bool tokenVerified = false)
        {
            Cause.TrySetResult(cause);
            return Task.CompletedTask;
        }
    }

    private sealed class ScopeProbeRunner(AmbientClusterScopes scopes, IConfigActionRunner inner) : IConfigActionRunner
    {
        public TaskCompletionSource<bool> ScopeAtCall { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> TryRunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
        {
            ScopeAtCall.TrySetResult(scopes.Current is not null);
            return inner.TryRunAsync(action, cancellationToken);
        }
    }

    private sealed class ProbeSink(Func<string> observe) : IWorkloadSessionSink
    {
        public TaskCompletionSource<string> State { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<string> CommandResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnSnapshotAsync(Guid instanceId, SnapshotPayloadEnvelope snapshot, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask OnDeviceStateAsync(Guid instanceId, DeviceStateMessage state, CancellationToken cancellationToken = default)
        {
            State.TrySetResult(observe());
            return ValueTask.CompletedTask;
        }

        public ValueTask OnDiscoveredDeviceAsync(Guid instanceId, DiscoveredDeviceMessage discovered, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask OnHealthAsync(Guid instanceId, AdapterHealthMessage health, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask OnCommandResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken cancellationToken = default)
        {
            CommandResponse.TrySetResult(observe());
            return ValueTask.CompletedTask;
        }
    }

    private sealed class GatewaySocket : WebSocket
    {
        private readonly Channel<string?> inbound = Channel.CreateUnbounded<string?>();
        private readonly ConcurrentQueue<string> acked = new();

        public GatewaySocket(string hello) => inbound.Writer.TryWrite(hello);

        public string? CloseDescription { get; private set; }

        public TaskCompletionSource HelloAcknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyCollection<string> AckedMessageIds => [.. acked];

        public void Send(string frame) => inbound.Writer.TryWrite(frame);

        public void Close() => inbound.Writer.TryWrite(null);

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public TaskCompletionSource? CloseGate { get; set; }

        public Func<bool> AbandonedAtClose { get; set; } = () => false;

        public TaskCompletionSource<bool> CloseEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource? PeerCloseReply { get; set; }

        public override async Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            await CloseOutputAsync(closeStatus, statusDescription, cancellationToken);
            if (PeerCloseReply is { } reply) await reply.Task;
        }

        public override async Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            CloseDescription ??= statusDescription;
            CloseEntered.TrySetResult(AbandonedAtClose());
            if (CloseGate is { } gate) await gate.Task;
        }
        public override void Dispose() { }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var frame = await inbound.Reader.ReadAsync(cancellationToken);
            if (frame is null) return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);

            var bytes = Encoding.UTF8.GetBytes(frame);
            bytes.CopyTo(buffer.Array!, buffer.Offset);
            return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
            CancellationToken cancellationToken)
        {
            var parsed = SessionProtocol.Parse(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
            if (parsed.Envelope is { Type: SessionFrameType.HelloAck }) HelloAcknowledged.TrySetResult();
            if (parsed.Envelope is { Type: SessionFrameType.Ack } ack &&
                SessionProtocol.TryReadPayload<AckFrame>(ack) is { IsSuccess: true, Payload: { } frame })
                acked.Enqueue(frame.AckedMessageId);
            return Task.CompletedTask;
        }
    }
}
