using System.Net.WebSockets;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class PoolSessionWebSocketTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly JsonElement NullPayload = JsonDocument.Parse("null").RootElement;

    [Fact]
    public async Task A_text_message_that_is_not_valid_text_ends_the_session_as_a_protocol_error_with_one_error_line()
    {
        await using var wire = await Wire.StartAsync();
        var logs = new RecordingLoggerFactory();
        await using var session = new PoolSession(wire.Pool, wire.Pool, new PoolSessionOptions(), new FakeTimeProvider(), logs.CreateLogger("session"));
        var run = session.RunAsync(CancellationToken.None);

        await wire.Server.WebSocket.SendAsync(new byte[] { 0xFF }, WebSocketMessageType.Text, true, CancellationToken.None).WaitAsync(HangGuard);

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.ProtocolError);
        logs.Entries.Count(entry => entry.Level == LogLevel.Error).Should().Be(1);
    }

    [Fact]
    public async Task A_socket_that_the_pool_aborts_while_the_session_reads_ends_as_a_lost_peer_without_an_error_line()
    {
        await using var wire = await Wire.StartAsync();
        var logs = new RecordingLoggerFactory();
        await using var session = new PoolSession(wire.Pool, wire.Pool, new PoolSessionOptions(), new FakeTimeProvider(), logs.CreateLogger("session"));
        var run = session.RunAsync(CancellationToken.None);

        wire.Client.Abort();

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.PeerClosed);
        logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task A_session_that_starts_reading_a_socket_already_aborted_ends_as_a_lost_peer_without_an_error_line()
    {
        await using var wire = await Wire.StartAsync();
        await using var peer = new DuplexStreams();
        var logs = new RecordingLoggerFactory();
        await using var session = new PoolSession(wire.Server, peer.AOutput, new PoolSessionOptions(), new FakeTimeProvider(), logs.CreateLogger("session"));

        wire.Server.WebSocket.Abort();
        var run = session.RunAsync(CancellationToken.None);

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.PeerClosed);
        logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task A_hello_sent_as_a_text_message_that_is_not_valid_text_is_a_handshake_closed_refusal()
    {
        await using var wire = await Wire.StartAsync();
        var accept = PoolHandshake.AcceptAsync(wire.Server, wire.Server, "1.2.0", 5, _ => null, new FakeTimeProvider(), CancellationToken.None);

        await wire.Client.SendAsync(new byte[] { 0xFF }, WebSocketMessageType.Text, true, CancellationToken.None).WaitAsync(HangGuard);
        var result = await accept.WaitAsync(HangGuard);

        result.Should().Be(new PoolHandshakeResult(false, null, "handshake_closed"));
    }

    [Fact]
    public async Task An_answer_written_to_a_socket_the_session_closed_is_read_as_a_loss_and_logs_no_error()
    {
        await using var wire = await Wire.StartAsync();
        await using var peer = new DuplexStreams();
        var logs = new RecordingLoggerFactory();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = new PoolSession(peer.AInput, wire.Server, new PoolSessionOptions(), new FakeTimeProvider(), logs.CreateLogger("backend"));
        backend.Handle("work", async (_, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return default;
        });
        var run = backend.RunAsync(CancellationToken.None);
        var request = PoolProtocolJson.ToFrame(PoolFrameKind.Request, new PoolRequest(1, "work", NullPayload, null, null), PoolProtocolJson.Default.PoolRequest);
        await PoolFrameCodec.WriteAsync(peer.BOutput, request, CancellationToken.None);
        await entered.Task.WaitAsync(HangGuard);

        wire.Server.WebSocket.Abort();
        release.SetResult();
        await logs.WaitForAsync(entry => entry.Level == LogLevel.Debug && entry.Message.Contains("frame for request 1 was not sent", StringComparison.Ordinal) || entry.Level >= LogLevel.Error);

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.PeerClosed);
        logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task A_heartbeat_written_to_a_socket_the_session_closed_is_read_as_a_loss_and_faults_no_task()
    {
        var unobserved = new List<Exception>();
        void Observe(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            lock (unobserved)
            {
                unobserved.AddRange(args.Exception.Flatten().InnerExceptions);
            }
        }

        TaskScheduler.UnobservedTaskException += Observe;
        try
        {
            await using var wire = await Wire.StartAsync();
            await using var peer = new DuplexStreams();
            var logs = new RecordingLoggerFactory();
            var time = new FakeTimeProvider();
            var options = new PoolSessionOptions();
            await using var backend = new PoolSession(peer.AInput, wire.Server, options, time, logs.CreateLogger("backend"));
            var run = backend.RunAsync(CancellationToken.None);

            wire.Server.WebSocket.Abort();
            time.Advance(options.HeartbeatInterval);
            await logs.WaitForAsync(entry => entry.Level == LogLevel.Debug && entry.Message.Contains("heartbeat was not sent", StringComparison.Ordinal) || entry.Level >= LogLevel.Error);
            var end = await run.WaitAsync(HangGuard);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            end.Should().Be(PoolSessionEnd.PeerClosed);
            logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
            bool transportFault;
            lock (unobserved)
            {
                transportFault = unobserved.Any(exception => exception is NotSupportedException or WebSocketException or IOException or ObjectDisposedException);
            }

            transportFault.Should().BeFalse("a write to a socket the session closed is read as a loss");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Observe;
        }
    }

    private sealed class Wire : IAsyncDisposable
    {
        private readonly LoopbackPoolGateway gateway;
        private readonly LoopbackPoolConnection connection;

        private Wire(LoopbackPoolGateway gateway, LoopbackPoolConnection connection, ClientWebSocket client, WebSocketStream server, WebSocketStream pool)
        {
            this.gateway = gateway;
            this.connection = connection;
            Client = client;
            Server = server;
            Pool = pool;
        }

        public ClientWebSocket Client { get; }

        public WebSocketStream Server { get; }

        public WebSocketStream Pool { get; }

        public static async Task<Wire> StartAsync()
        {
            var gateway = await LoopbackPoolGateway.StartAsync();
            var client = new ClientWebSocket();
            var dial = client.ConnectAsync(new Uri(gateway.Address, "/ws/pools/garage"), CancellationToken.None);
            var connection = await gateway.NextAsync();
            var server = await connection.AcceptAsync();
            await dial.WaitAsync(HangGuard);
            var pool = WebSocketStream.Create(client, WebSocketMessageType.Binary, PoolDeadlines.SocketClose);
            return new Wire(gateway, connection, client, server, pool);
        }

        public async ValueTask DisposeAsync()
        {
            await Pool.DisposeAsync();
            await Server.DisposeAsync();
            Client.Dispose();
            connection.Release();
            await gateway.DisposeAsync();
        }
    }
}
