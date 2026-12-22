using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
using Xunit;

namespace Reeve.Api.Tests.Workloads;

public sealed class WorkloadGatewaySessionTokenTests
{
    private const string RawToken = "rwt_test";

    private static readonly DateTimeOffset Start = new(2026, 11, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Instance = new("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Ping = TimeSpan.FromSeconds(25);

    [Fact]
    public async Task A_session_is_asked_once_to_renew_its_token_when_the_expiry_comes_near()
    {
        await using var session = await LiveSession.OpenAsync(expiresAtUtc: Start.AddSeconds(400));

        for (var tick = 0; tick < 3; tick++) await session.TickAsync();
        var askedOutsideTheWindow = session.Sent(SessionFrameType.Reauth);
        await session.TickAsync();
        var askedInsideTheWindow = session.Sent(SessionFrameType.Reauth);
        for (var tick = 0; tick < 8; tick++) await session.TickAsync();

        askedOutsideTheWindow.Should().Be(0);
        askedInsideTheWindow.Should().Be(1);
        session.Sent(SessionFrameType.Reauth).Should().Be(1);
        session.Sent(SessionFrameType.Heartbeat).Should().Be(12);
        session.Completion.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_session_whose_token_does_not_expire_is_never_asked_to_renew_it()
    {
        await using var session = await LiveSession.OpenAsync();

        for (var tick = 0; tick < 8; tick++) await session.TickAsync();

        session.Sent(SessionFrameType.Reauth).Should().Be(0);
    }

    [Fact]
    public async Task A_session_closes_once_its_token_reads_as_revoked()
    {
        await using var session = await LiveSession.OpenAsync();
        await session.TickAsync();
        await session.TickAsync();
        await session.TokenCheckedAsync();
        var openWhileActive = !session.Completion.IsCompleted;

        session.StoredToken = _ => Task.FromResult<WorkloadTokenInfo?>(null);
        await session.TickAsync();
        session.Advance(Ping);
        await session.Completion.WaitAsync(Bound);

        openWhileActive.Should().BeTrue();
        session.CloseDescription.Should().Be("token revoked");
        session.DisconnectCause.Should().Be(WorkloadSessionDisconnectCause.ServerRevokedToken);
    }

    [Fact]
    public async Task A_database_that_refuses_the_token_check_leaves_the_session_open_and_its_heartbeat_running()
    {
        await using var session = await LiveSession.OpenAsync();
        session.StoredToken = _ => throw new InvalidOperationException("the database is away");

        for (var check = 0; check < 2; check++)
        {
            await session.TickAsync();
            await session.TickAsync();
            await session.TokenCheckedAsync();
        }

        session.Checks.Should().Be(2);
        session.Sent(SessionFrameType.Heartbeat).Should().Be(4);
        session.Completion.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_database_that_does_not_answer_delays_no_heartbeat_and_a_later_check_still_finds_the_revocation()
    {
        await using var session = await LiveSession.OpenAsync();
        session.StoredToken = async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        };

        await session.TickAsync();
        await session.TickAsync();
        await session.CheckStarted.WaitAsync(Bound);
        var heartbeatsWhileTheCheckHangs = session.Sent(SessionFrameType.Heartbeat);
        session.Advance(TimeSpan.FromSeconds(5));
        await session.TokenCheckedAsync();
        var openAfterTheBound = !session.Completion.IsCompleted;

        session.StoredToken = _ => Task.FromResult<WorkloadTokenInfo?>(null);
        await session.TickAsync();
        session.Advance(Ping);
        await session.Completion.WaitAsync(Bound);

        heartbeatsWhileTheCheckHangs.Should().Be(2);
        openAfterTheBound.Should().BeTrue();
        session.DisconnectCause.Should().Be(WorkloadSessionDisconnectCause.ServerRevokedToken);
    }

    private sealed class LiveSession : IAsyncDisposable
    {
        private readonly GatewayTime time = new(Start);
        private readonly GatewaySocket socket = new();
        private readonly TaskCompletionSource checkStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int checks;

        private LiveSession(DateTimeOffset? expiresAtUtc)
        {
            var token = new WorkloadTokenInfo(Guid.NewGuid(), Instance, "rwt_pre", Start, expiresAtUtc, null, IsActive: true);
            StoredToken = _ => Task.FromResult<WorkloadTokenInfo?>(token);
            var context = new DefaultHttpContext { RequestServices = Services(token) };
            Completion = WorkloadGatewayEndpoint.RunSessionForTestAsync(
                context, socket, Instance, RawToken, token, source: "test", CancellationToken.None);
        }

        public Func<CancellationToken, Task<WorkloadTokenInfo?>> StoredToken { get; set; }

        public Task Completion { get; }

        public Task CheckStarted => checkStarted.Task;

        public int Checks => Volatile.Read(ref checks);

        public string? CloseDescription => socket.CloseDescription;

        public WorkloadSessionDisconnectCause? DisconnectCause { get; private set; }

        public static async Task<LiveSession> OpenAsync(DateTimeOffset? expiresAtUtc = null)
        {
            var session = new LiveSession(expiresAtUtc);
            await session.time.PingArmedAsync();
            await session.time.TokenCheckArmedAsync();
            return session;
        }

        public int Sent(SessionFrameType type) => socket.Sent.Count(sent => sent == type);

        public void Advance(TimeSpan by) => time.Advance(by);

        public Task TokenCheckedAsync() => time.TokenCheckArmedAsync();

        public async Task TickAsync()
        {
            time.Advance(Ping);
            await time.PingArmedAsync();
            await socket.ReceiveFromPeerAsync();
        }

        public async ValueTask DisposeAsync()
        {
            socket.Disconnect();
            await Completion.WaitAsync(Bound);
        }

        private ServiceProvider Services(WorkloadTokenInfo token)
        {
            var services = new ServiceCollection();
            services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
            var clock = Substitute.For<ISystemClock>();
            clock.UtcNow.Returns(_ => time.GetUtcNow());
            services.AddSingleton(clock);
            services.AddSingleton<TimeProvider>(time);
            services.AddSingleton(Substitute.For<IWorkloadSessionRegistry>());
            services.AddSingleton(Substitute.For<IWorkloadSessionSink>());
            services.AddSingleton(Substitute.For<IWorkloadHandshakeRateLimiter>());
            services.AddSingleton(Options.Create(new WorkloadGatewayOptions()));
            var recorder = Substitute.For<IWorkloadSessionDiagnosticsRecorder>();
            recorder.RecordDisconnectAsync(default, default, default, default, default).ReturnsForAnyArgs(call =>
            {
                DisconnectCause = call.Arg<WorkloadSessionDisconnectCause>();
                return Task.CompletedTask;
            });
            services.AddSingleton(recorder);
            var tokens = Substitute.For<IWorkloadTokenService>();
            tokens.ResolveAsync(RawToken, Arg.Any<CancellationToken>()).Returns(token);
            tokens.ResolveStrictAsync(RawToken, Arg.Any<CancellationToken>()).Returns(call =>
            {
                Interlocked.Increment(ref checks);
                checkStarted.TrySetResult();
                return StoredToken(call.Arg<CancellationToken>());
            });
            services.AddScoped(_ => tokens);
            return services.BuildServiceProvider(validateScopes: false);
        }
    }

    private sealed class GatewayTime(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private readonly SemaphoreSlim pings = new(0);
        private readonly SemaphoreSlim tokenChecks = new(0);

        public Task PingArmedAsync() => ArmedAsync(pings);

        public Task TokenCheckArmedAsync() => ArmedAsync(tokenChecks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == Ping) pings.Release();
            if (dueTime == Ping * 2) tokenChecks.Release();
            return timer;
        }

        private static async Task ArmedAsync(SemaphoreSlim armed)
        {
            if (!await armed.WaitAsync(Bound)) throw new TimeoutException("The session armed no timer.");
        }
    }

    private sealed class GatewaySocket : WebSocket
    {
        private readonly Channel<string?> inbound = Channel.CreateUnbounded<string?>();
        private readonly SemaphoreSlim acks = new(0);

        public GatewaySocket() => inbound.Writer.TryWrite(SessionProtocol.Serialize(SessionProtocol.CreateHello(
            new HelloFrame(Instance.ToString(), "1.0.0", "spec-hash", new ProtocolRange("1", "1")))));

        public ConcurrentQueue<SessionFrameType> Sent { get; } = new();

        public string? CloseDescription { get; private set; }

        public async Task ReceiveFromPeerAsync()
        {
            inbound.Writer.TryWrite(SessionProtocol.Serialize(SessionProtocol.CreateSnapshot(new SnapshotPayload([], []))));
            if (!await acks.WaitAsync(Bound)) throw new TimeoutException("The session acknowledged no frame.");
        }

        public void Disconnect() => inbound.Writer.TryWrite(null);

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override void Dispose() { }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            CloseDescription ??= statusDescription;
            return Task.CompletedTask;
        }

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
            if (SessionProtocol.Parse(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count)).Envelope is { } envelope)
            {
                Sent.Enqueue(envelope.Type);
                if (envelope.Type == SessionFrameType.Ack) acks.Release();
            }

            return Task.CompletedTask;
        }
    }
}
