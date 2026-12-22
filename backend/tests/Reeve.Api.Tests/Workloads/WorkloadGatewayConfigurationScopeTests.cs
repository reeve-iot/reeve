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
    public async Task A_frame_sees_a_change_made_after_the_socket_opened()
    {
        var view = new ConfigView<string>(scopes, generations, StateType);
        var sink = new ProbeSink(() => view.TryGet());
        await using var session = await OpenSessionAsync(sink);

        store.Publish((StateType, "after"));
        session.Socket.Send(StateFrame());

        (await sink.State.Task.WaitAsync(Bound)).Should().Be("after");
    }

    [Fact]
    public async Task The_session_loops_carry_no_scope_of_the_request_that_opened_the_socket()
    {
        var sink = new ProbeSink(() => scopes.Current is null ? Unscoped : "scoped");
        await using var session = await OpenSessionAsync(sink);

        session.Socket.Send(StateFrame());

        (await sink.State.Task.WaitAsync(Bound)).Should().Be(Unscoped);
    }

    private static string StateFrame() =>
        SessionProtocol.Serialize(SessionProtocol.CreateData(new DeviceStateMessage("dev", new Dictionary<string, object> { ["on"] = true })));

    private static string HelloFrame() =>
        SessionProtocol.Serialize(SessionProtocol.CreateHello(
            new HelloFrame(Instance.ToString(), "1.0.0", "spec-hash", new ProtocolRange("1", "1"))));

    private async Task<OpenSession> OpenSessionAsync(IWorkloadSessionSink sink)
    {
        var socket = new GatewaySocket(HelloFrame());
        var tokenInfo = new WorkloadTokenInfo(Guid.NewGuid(), Instance, "rwt_pre", Now, null, null, IsActive: true);
        var context = new DefaultHttpContext { RequestServices = Services(sink, tokenInfo) };

        Task completion;
        using (scopes.BeginUnitOfWork())
        {
            generations.TryPin();
            completion = WorkloadGatewayEndpoint.RunSessionForTestAsync(
                context, socket, Instance, "rwt_test", tokenInfo, source: "test", CancellationToken.None);
        }

        await socket.HelloAcknowledged.Task.WaitAsync(Bound);
        return new OpenSession(socket, completion);
    }

    private static ServiceProvider Services(IWorkloadSessionSink sink, WorkloadTokenInfo tokenInfo)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        services.AddSingleton(clock);
        services.AddSingleton(Substitute.For<IWorkloadSessionRegistry>());
        services.AddSingleton(sink);
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new WorkloadObservationReplicationOptions()));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new WorkloadGatewayOptions { ServerPingSeconds = 3600 }));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IWorkloadRegistrationFence>(
            sp => new WorkloadRegistrationFence(sp.GetRequiredService<TimeProvider>()));
        var observations = Substitute.For<IObservationSessionFactory>();
        observations.ReserveAsync(default, default, default, default).ReturnsForAnyArgs(call =>
            Task.FromResult(new ObservationRegistration(call.ArgAt<Guid>(0), call.ArgAt<Guid>(1), call.ArgAt<long>(2), null)));
        observations.CreateAsync(default!, default!, default!, default)
            .ReturnsForAnyArgs(Task.FromResult<IObservationSession>(NoObservationSession.Instance));
        services.AddSingleton(observations);
        var rateLimiter = Substitute.For<IWorkloadHandshakeRateLimiter>();
        rateLimiter.TryAcquireAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);
        services.AddSingleton(rateLimiter);
        var tokens = Substitute.For<IWorkloadTokenService>();
        tokens.ResolveAsync("rwt_test", Arg.Any<CancellationToken>()).Returns(tokenInfo);
        services.AddSingleton(tokens);
        return services.BuildServiceProvider();
    }

    private sealed class OpenSession(GatewaySocket socket, Task completion) : IAsyncDisposable
    {
        public GatewaySocket Socket => socket;

        public async ValueTask DisposeAsync()
        {
            socket.Close();
            await completion.WaitAsync(Bound);
        }
    }

    private sealed class ProbeSink(Func<string?> observe) : IWorkloadSessionSink
    {
        public TaskCompletionSource<string?> State { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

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

        public ValueTask OnCommandResponseAsync(Guid instanceId, AdapterCommandResponse response, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class GatewaySocket : WebSocket
    {
        private readonly Channel<string?> inbound = Channel.CreateUnbounded<string?>();

        public GatewaySocket(string hello) => inbound.Writer.TryWrite(hello);

        public TaskCompletionSource HelloAcknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Send(string frame) => inbound.Writer.TryWrite(frame);

        public void Close() => inbound.Writer.TryWrite(null);

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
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
            return Task.CompletedTask;
        }
    }
}
