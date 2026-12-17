using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Reeve.PluginHost.Tests.Files;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class ConnectedPoolHostTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task Two_frames_written_back_to_back_are_read_as_two_frames_over_the_socket()
    {
        await using var gateway = await LoopbackPoolGateway.StartAsync();
        using var client = new ClientWebSocket();
        var dial = client.ConnectAsync(new Uri(gateway.Address, "/ws/pools/garage"), CancellationToken.None);
        var connection = await gateway.NextAsync();
        await using var server = await connection.AcceptAsync();
        await dial.WaitAsync(HangGuard);
        await using var pool = WebSocketStream.Create(client, WebSocketMessageType.Binary, PoolDeadlines.SocketClose);
        var large = new byte[70_000];
        Random.Shared.NextBytes(large);

        await PoolFrameCodec.WriteAsync(pool, new PoolFrame(PoolFrameKind.Request, new byte[] { 1, 2, 3 }), CancellationToken.None);
        await PoolFrameCodec.WriteAsync(pool, new PoolFrame(PoolFrameKind.Response, large), CancellationToken.None);
        await PoolFrameCodec.WriteAsync(pool, new PoolFrame(PoolFrameKind.Cancel, new byte[] { 9 }), CancellationToken.None);

        var first = await PoolFrameCodec.ReadAsync(server, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        var second = await PoolFrameCodec.ReadAsync(server, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        var third = await PoolFrameCodec.ReadAsync(server, CancellationToken.None).AsTask().WaitAsync(HangGuard);

        first!.Value.Kind.Should().Be(PoolFrameKind.Request);
        first.Value.Payload.ToArray().Should().Equal(1, 2, 3);
        second!.Value.Kind.Should().Be(PoolFrameKind.Response);
        second.Value.Payload.ToArray().Should().Equal(large);
        third!.Value.Kind.Should().Be(PoolFrameKind.Cancel);
        third.Value.Payload.ToArray().Should().Equal(9);
        connection.Release();
    }

    [Fact]
    public async Task A_frame_is_read_while_frames_are_being_written_over_the_socket()
    {
        await using var gateway = await LoopbackPoolGateway.StartAsync();
        using var client = new ClientWebSocket();
        var dial = client.ConnectAsync(new Uri(gateway.Address, "/ws/pools/garage"), CancellationToken.None);
        var connection = await gateway.NextAsync();
        await using var server = await connection.AcceptAsync();
        await dial.WaitAsync(HangGuard);
        await using var pool = WebSocketStream.Create(client, WebSocketMessageType.Binary, PoolDeadlines.SocketClose);

        var pending = PoolFrameCodec.ReadAsync(pool, CancellationToken.None).AsTask();
        pending.IsCompleted.Should().BeFalse();
        for (var index = 0; index < 20; index++)
        {
            await PoolFrameCodec.WriteAsync(pool, new PoolFrame(PoolFrameKind.Heartbeat, new byte[] { (byte)index }), CancellationToken.None);
        }

        await PoolFrameCodec.WriteAsync(server, new PoolFrame(PoolFrameKind.Response, new byte[] { 42 }), CancellationToken.None);
        var received = await pending.WaitAsync(HangGuard);
        var echoed = new List<byte>();
        for (var index = 0; index < 20; index++)
        {
            echoed.Add((await PoolFrameCodec.ReadAsync(server, CancellationToken.None).AsTask().WaitAsync(HangGuard))!.Value.Payload.Span[0]);
        }

        received!.Value.Kind.Should().Be(PoolFrameKind.Response);
        received.Value.Payload.ToArray().Should().Equal(42);
        echoed.Should().Equal(Enumerable.Range(0, 20).Select(index => (byte)index));
        connection.Release();
    }

    [Fact]
    public async Task It_dials_the_route_of_its_pool_with_the_bearer_token_and_sends_its_hello()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();

        var connection = await rig.Gateway.NextAsync();
        var accepted = await rig.AcceptAsync(connection, _ => null);

        connection.Path.Should().Be("/ws/pools/garage");
        (connection.Authorization == "Bearer " + rig.Token).Should().BeTrue("the dial carries the bearer token");
        accepted.Result.Accepted.Should().BeTrue();
        accepted.Result.Hello!.PoolId.Should().Be("garage");
        accepted.Result.Hello.Build.Should().Be(PoolBuild.Current);
        accepted.Result.Hello.PoolReplicaId.Should().NotBe(Guid.Empty).And.Be(rig.Host!.ReplicaId);
        await accepted.Stream.DisposeAsync();
        (await rig.Run!.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.SessionLost);
    }

    [Fact]
    public async Task A_url_with_a_path_and_the_http_scheme_is_dialled_below_that_path()
    {
        await using var rig = await Rig.StartAsync(scheme: "http", basePath: "/base/");
        rig.Start();

        var connection = await rig.Gateway.NextAsync();

        connection.Path.Should().Be("/base/ws/pools/garage");
    }

    [Fact]
    public async Task A_refused_handshake_is_retried_and_the_next_accepted_session_runs()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var first = await rig.Gateway.NextAsync();
        var refused = await rig.AcceptAsync(first, _ => "pool_already_connected");
        await rig.Time.WhenTimerCreated(Rig.FirstDelay).WaitAsync(HangGuard);

        rig.Time.Advance(Rig.FirstDelay);
        var second = await rig.Gateway.NextAsync();
        var accepted = await rig.AcceptAsync(second, _ => null);
        await using var host = rig.StartServerSession(accepted.Stream);
        var response = await host.Session.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse).WaitAsync(HangGuard);

        refused.Result.Refusal.Should().Be("pool_already_connected");
        accepted.Result.Hello!.PoolReplicaId.Should().Be(refused.Result.Hello!.PoolReplicaId);
        response.Build.Should().Be(PoolBuild.Current);
        await host.EndAsync();
        (await rig.Run!.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.SessionLost);
    }

    [Fact]
    public async Task An_http_refusal_is_retried()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var first = await rig.Gateway.NextAsync();
        await first.RefuseAsync(Unauthorized);
        await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("HTTP 401", StringComparison.Ordinal)).WaitAsync(HangGuard);
        await rig.Time.WhenTimerCreated(Rig.FirstDelay).WaitAsync(HangGuard);

        rig.Time.Advance(Rig.FirstDelay);
        var second = await rig.Gateway.NextAsync();
        var accepted = await rig.AcceptAsync(second, _ => null);

        accepted.Result.Accepted.Should().BeTrue();
        await accepted.Stream.DisposeAsync();
        (await rig.Run!.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.SessionLost);
    }

    [Fact]
    public async Task A_backend_that_is_not_listening_is_retried()
    {
        await using var rig = await Rig.StartAsync(listening: false);
        rig.Start();
        await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("250 ms", StringComparison.Ordinal)).WaitAsync(HangGuard);
        await rig.Time.WhenTimerCreated(Rig.FirstDelay).WaitAsync(HangGuard);

        rig.Time.Advance(Rig.FirstDelay);

        await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("500 ms", StringComparison.Ordinal)).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_dial_whose_upgrade_is_never_answered_fails_at_the_handshake_timeout_and_is_retried()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var silent = await rig.Gateway.NextAsync();
        await rig.Time.WhenTimerCreated(PoolHandshake.Timeout).WaitAsync(HangGuard);
        rig.Run!.IsCompleted.Should().BeFalse("the peer holds the dial and the deadline has not passed");

        rig.Time.Advance(PoolHandshake.Timeout);
        await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Message.Contains($"did not answer the connection or the upgrade within {PoolHandshake.Timeout.TotalSeconds:0} s", StringComparison.Ordinal) && entry.Message.Contains("250 ms", StringComparison.Ordinal)).WaitAsync(HangGuard);
        await rig.Time.WhenTimerCreated(Rig.FirstDelay).WaitAsync(HangGuard);
        silent.Release();
        rig.Time.Advance(Rig.FirstDelay);
        var second = await rig.Gateway.NextAsync();
        var accepted = await rig.AcceptAsync(second, _ => null);

        accepted.Result.Accepted.Should().BeTrue();
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
        await accepted.Stream.DisposeAsync();
        (await rig.Run.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.SessionLost);
    }

    [Fact]
    public async Task After_an_accepted_session_ended_it_returns_the_session_lost_code_and_does_not_dial_again()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var connection = await rig.Gateway.NextAsync();
        var accepted = await rig.AcceptAsync(connection, _ => null);

        await accepted.Stream.DisposeAsync();
        var exitCode = await rig.Run!.WaitAsync(HangGuard);

        exitCode.Should().Be(PoolHostExitCodes.SessionLost);
        rig.Gateway.HasPending.Should().BeFalse();
        rig.Logs.Entries.Should().NotContain(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task A_stop_while_it_waits_returns_zero()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var first = await rig.Gateway.NextAsync();
        await first.RefuseAsync(Unauthorized);
        await rig.Time.WhenTimerCreated(Rig.FirstDelay).WaitAsync(HangGuard);

        await rig.StopAsync();

        (await rig.Run!.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.Ok);
        rig.Gateway.HasPending.Should().BeFalse();
    }

    [Fact]
    public async Task A_stop_while_a_dial_is_in_flight_returns_zero()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var pending = await rig.Gateway.NextAsync();

        await rig.StopAsync();

        (await rig.Run!.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.Ok);
        pending.Release();
    }

    [Fact]
    public async Task A_stop_while_the_handshake_is_pending_returns_zero()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var connection = await rig.Gateway.NextAsync();
        await using var stream = await connection.AcceptAsync();

        await rig.StopAsync();

        (await rig.Run!.WaitAsync(HangGuard)).Should().Be(PoolHostExitCodes.Ok);
    }

    [Fact]
    public async Task A_session_that_ends_at_the_backends_shutdown_request_logs_one_information_line_without_the_token_and_returns_zero()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var connection = await rig.Gateway.NextAsync();
        var accepted = await rig.AcceptAsync(connection, _ => null);
        await using var host = rig.StartServerSession(accepted.Stream);
        await host.Session.CallAsync(PoolTargets.Shutdown, new PoolShutdown(null), PoolProtocolJson.Default.PoolShutdown, PoolProtocolJson.Default.PoolEmpty).WaitAsync(HangGuard);
        await host.EndAsync();

        var exitCode = await rig.Run!.WaitAsync(HangGuard);

        var lines = rig.Logs.Entries.Where(entry => entry.Category.EndsWith(nameof(ConnectedPoolHost), StringComparison.Ordinal)).ToList();
        lines.Any(line => (line.Message + line.Exception).Contains(rig.Token, StringComparison.Ordinal)).Should().BeFalse("no log line holds a secret");
        exitCode.Should().Be(PoolHostExitCodes.Ok);
        lines.Count(line => line.Level == LogLevel.Information && line.Message.Contains("asked the pool garage to shut down", StringComparison.Ordinal)).Should().Be(1);
        rig.Logs.Entries.Should().NotContain(entry => entry.Message.Contains("stop signal", StringComparison.Ordinal));
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task The_shutdown_line_names_the_reason_the_backend_gave()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var connection = await rig.Gateway.NextAsync();
        var accepted = await rig.AcceptAsync(connection, _ => null);
        await using var host = rig.StartServerSession(accepted.Stream);
        await host.Session.CallAsync(PoolTargets.Shutdown, new PoolShutdown("its token was rotated"), PoolProtocolJson.Default.PoolShutdown, PoolProtocolJson.Default.PoolEmpty).WaitAsync(HangGuard);
        await host.EndAsync();

        var exitCode = await rig.Run!.WaitAsync(HangGuard);

        rig.Logs.Entries.Any(entry => (entry.Message + entry.Exception).Contains(rig.Token, StringComparison.Ordinal)).Should().BeFalse("no log line holds a secret");
        exitCode.Should().Be(PoolHostExitCodes.Ok);
        var line = rig.Logs.Entries.Single(entry => entry.Category.EndsWith(nameof(ConnectedPoolHost), StringComparison.Ordinal) && entry.Message.Contains("asked the pool", StringComparison.Ordinal));
        line.Level.Should().Be(LogLevel.Information);
        line.Message.Should().Be("The backend asked the pool garage to shut down: its token was rotated. The pool ends with exit code 0.");
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_reason_longer_than_its_bound_or_with_control_characters_is_logged_bounded_and_printable()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var connection = await rig.Gateway.NextAsync();
        var accepted = await rig.AcceptAsync(connection, _ => null);
        await using var host = rig.StartServerSession(accepted.Stream);
        var reason = "line one\r\nline\ttwo\u0007 " + new string('x', 400);
        await host.Session.CallAsync(PoolTargets.Shutdown, new PoolShutdown(reason), PoolProtocolJson.Default.PoolShutdown, PoolProtocolJson.Default.PoolEmpty).WaitAsync(HangGuard);
        await host.EndAsync();

        await rig.Run!.WaitAsync(HangGuard);

        rig.Logs.Entries.Any(entry => (entry.Message + entry.Exception).Contains(rig.Token, StringComparison.Ordinal)).Should().BeFalse("no log line holds a secret");
        var line = rig.Logs.Entries.Single(entry => entry.Category.EndsWith(nameof(ConnectedPoolHost), StringComparison.Ordinal) && entry.Message.Contains("asked the pool", StringComparison.Ordinal));
        line.Message.Should().StartWith("The backend asked the pool garage to shut down: ").And.EndWith(". The pool ends with exit code 0.");
        var logged = line.Message["The backend asked the pool garage to shut down: ".Length..^". The pool ends with exit code 0.".Length];
        logged.Length.Should().Be(200);
        logged.Should().StartWith("line onelinetwo xxx");
        logged.Any(char.IsControl).Should().BeFalse();
    }

    [Fact]
    public async Task A_stop_signal_logs_no_requested_shutdown_line()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var connection = await rig.Gateway.NextAsync();
        var accepted = await rig.AcceptAsync(connection, _ => null);
        await using var host = rig.StartServerSession(accepted.Stream);
        await host.Session.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse).WaitAsync(HangGuard);

        await rig.StopAsync();
        var exitCode = await rig.Run!.WaitAsync(HangGuard);

        exitCode.Should().Be(PoolHostExitCodes.Ok);
        rig.Logs.Entries.Should().NotContain(entry => entry.Message.Contains("to shut down", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_accepted_session_is_logged_with_the_replica_and_the_backends_build_while_the_session_runs()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var handshake = await rig.AcceptAsync(await rig.Gateway.NextAsync(), _ => null);
        await using var host = rig.StartServerSession(handshake.Stream);
        await host.Session.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse).WaitAsync(HangGuard);

        Func<RecordingLoggerFactory.Entry, bool> acceptedLine = entry => entry.Level == LogLevel.Information && entry.Category.EndsWith(nameof(ConnectedPoolHost), StringComparison.Ordinal) && entry.Message.Contains("accepted", StringComparison.Ordinal);
        await rig.Logs.WaitForAsync(acceptedLine).WaitAsync(HangGuard);
        var line = rig.Logs.Entries.Single(acceptedLine).Message;

        rig.Run!.IsCompleted.Should().BeFalse("the session still runs");
        line.Should().Contain("garage").And.Contain(rig.Host!.ReplicaId.ToString()).And.Contain(PoolBuild.Current);
        line.Should().NotContain(rig.Token);
        await host.EndAsync();
        await rig.Run.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task An_accepted_backend_build_with_hidden_characters_is_logged_in_its_printable_form()
    {
        var backendBuild = "backend\r\n[forged]\u202E\u2028" + new string('x', 400);
        await using var rig = await Rig.StartAsync();
        rig.Start();
        await using var stream = await (await rig.Gateway.NextAsync()).AcceptAsync();
        await PoolFrameCodec.ReadAsync(stream, CancellationToken.None).AsTask().WaitAsync(HangGuard);
        var ack = new PoolHelloAck(true, backendBuild, null, 5);
        await PoolFrameCodec.WriteAsync(stream, PoolProtocolJson.ToFrame(PoolFrameKind.HelloAck, ack, PoolProtocolJson.Default.PoolHelloAck), CancellationToken.None);
        await using var host = rig.StartServerSession(stream);
        await host.Session.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse).WaitAsync(HangGuard);

        Func<RecordingLoggerFactory.Entry, bool> acceptedLine = entry => entry.Level == LogLevel.Information && entry.Category.EndsWith(nameof(ConnectedPoolHost), StringComparison.Ordinal) && entry.Message.Contains("accepted", StringComparison.Ordinal);
        await rig.Logs.WaitForAsync(acceptedLine).WaitAsync(HangGuard);
        var line = rig.Logs.Entries.Single(acceptedLine).Message;

        line.Should().Contain(PoolBuild.Printable(backendBuild)).And.NotContain(backendBuild);
        line.Any(character => char.IsControl(character) || character is '\u202E' or '\u2028').Should().BeFalse();
        await host.EndAsync();
        await rig.Run!.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_stop_signal_is_logged_once_before_the_process_ends()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var accepted = await rig.AcceptAsync(await rig.Gateway.NextAsync(), _ => null);
        await using var host = rig.StartServerSession(accepted.Stream);
        await host.Session.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse).WaitAsync(HangGuard);

        await rig.StopAsync();
        var exitCode = await rig.Run!.WaitAsync(HangGuard);

        var stops = rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Information && entry.Message.Contains("stop signal", StringComparison.Ordinal)).ToList();
        exitCode.Should().Be(PoolHostExitCodes.Ok);
        stops.Should().ContainSingle().Which.Message.Should().Contain("garage").And.NotContain("to shut down").And.NotContain(rig.Token);
    }

    [Fact]
    public async Task A_build_mismatch_names_both_builds_in_its_one_warning()
    {
        const string BackendBuild = "backend-build-9";
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var connection = await rig.Gateway.NextAsync();
        await using var stream = await connection.AcceptAsync();
        var result = await PoolHandshake.AcceptAsync(stream, stream, BackendBuild, 5, _ => null, rig.ServerTime, CancellationToken.None).WaitAsync(HangGuard);
        await rig.Time.WhenTimerCreated(Rig.FirstDelay).WaitAsync(HangGuard);

        await rig.StopAsync();
        await rig.Run!.WaitAsync(HangGuard);

        result.Refusal.Should().Be(PoolRefusals.BuildMismatch);
        var warning = rig.Logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Which.Message;
        warning.Should().Contain(PoolRefusals.BuildMismatch).And.Contain(PoolBuild.Current).And.Contain(BackendBuild);
        warning.Should().NotContain(rig.Token);
    }

    [Fact]
    public async Task A_backend_build_with_hidden_characters_and_a_long_tail_is_logged_printable_and_cut()
    {
        var backendBuild = "backend\r\n[forged]\u202E\u2028" + new string('x', 400);
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var connection = await rig.Gateway.NextAsync();
        await using var stream = await connection.AcceptAsync();
        await PoolHandshake.AcceptAsync(stream, stream, backendBuild, 5, _ => null, rig.ServerTime, CancellationToken.None).WaitAsync(HangGuard);
        await rig.Time.WhenTimerCreated(Rig.FirstDelay).WaitAsync(HangGuard);

        await rig.StopAsync();
        await rig.Run!.WaitAsync(HangGuard);

        var warning = rig.Logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Which.Message;
        var printable = ("backend[forged]" + new string('x', 400))[..PoolBuild.MaxPrintableLength];
        warning.Should().Contain(printable).And.NotContain(printable + "x");
        warning.Any(character => char.IsControl(character) || character is '\u202E' or '\u2028').Should().BeFalse();
    }

    [Theory]
    [InlineData(SocketError.HostNotFound, null)]
    [InlineData(SocketError.TryAgain, null)]
    [InlineData(SocketError.NoData, null)]
    [InlineData(null, HttpRequestError.NameResolutionError)]
    public void A_host_name_that_does_not_resolve_is_named_as_such(SocketError? socketError, HttpRequestError? requestError)
    {
        using var socket = new ClientWebSocket();
        Exception failure = socketError is { } code
            ? new HttpRequestException(HttpRequestError.ConnectionError, "dial", new SocketException((int)code))
            : new HttpRequestException(requestError!.Value, "dial");

        var reason = ConnectedPoolHost.DescribeDialFailure(socket, new WebSocketException("dial", failure));

        reason.Should().Contain("host name").And.Contain("REEVE_POOL_URL").And.Contain("could not be resolved");
    }

    [Fact]
    public async Task A_refused_dial_logs_one_warning_and_no_error()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var connection = await rig.Gateway.NextAsync();
        await rig.AcceptAsync(connection, _ => "pool_already_connected");
        await rig.Time.WhenTimerCreated(Rig.FirstDelay).WaitAsync(HangGuard);

        await rig.StopAsync();
        await rig.Run!.WaitAsync(HangGuard);

        var warnings = rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Warning).ToList();
        warnings.Should().ContainSingle().Which.Message.Should().Contain("pool_already_connected").And.Contain("250 ms");
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task No_log_line_of_a_refused_and_an_accepted_dial_holds_the_token()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var unauthorised = await rig.Gateway.NextAsync();
        await unauthorised.RefuseAsync(Unauthorized);
        await rig.Time.WhenTimerCreated(Rig.FirstDelay).WaitAsync(HangGuard);
        rig.Time.Advance(Rig.FirstDelay);
        var refused = await rig.AcceptAsync(await rig.Gateway.NextAsync(), _ => "pool_already_connected");
        await rig.Time.WhenTimerCreated(Rig.SecondDelay).WaitAsync(HangGuard);
        rig.Time.Advance(Rig.SecondDelay);
        var mismatchConnection = await rig.Gateway.NextAsync();
        await using var mismatchStream = await mismatchConnection.AcceptAsync();
        var mismatched = await PoolHandshake.AcceptAsync(mismatchStream, mismatchStream, "another-backend-build", 5, _ => null, rig.ServerTime, CancellationToken.None).WaitAsync(HangGuard);
        await rig.Time.WhenTimerCreated(Rig.ThirdDelay).WaitAsync(HangGuard);
        rig.Time.Advance(Rig.ThirdDelay);
        var accepted = await rig.AcceptAsync(await rig.Gateway.NextAsync(), _ => null);
        await using var host = rig.StartServerSession(accepted.Stream);
        await host.Session.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse).WaitAsync(HangGuard);
        await rig.StopAsync();
        await host.EndAsync();
        await rig.Run!.WaitAsync(HangGuard);

        var lines = rig.Logs.Entries.Select(entry => entry.Message + entry.Exception).ToList();

        refused.Result.Accepted.Should().BeFalse();
        mismatched.Refusal.Should().Be(PoolRefusals.BuildMismatch);
        lines.Should().Contain(line => line.Contains("another-backend-build", StringComparison.Ordinal));
        lines.Should().Contain(line => line.Contains("stop signal", StringComparison.Ordinal));
        lines.Should().NotBeEmpty();
        lines.Any(line => line.Contains(rig.Token, StringComparison.Ordinal)).Should().BeFalse("no log line holds a secret");
    }

    [Fact]
    public async Task No_log_line_of_a_fetched_build_and_of_a_failed_fetch_holds_the_token()
    {
        const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        await using var rig = await Rig.StartAsync();
        var backend = new ScriptedPluginFiles();
        backend.OfferFixtureBuild("pool-fixture", Digest);
        backend.OfferFixtureBuild("pool-fixture-bare", Digest);
        rig.Start();
        var accepted = await rig.AcceptAsync(await rig.Gateway.NextAsync(), _ => null);
        await using var host = rig.StartServerSession(accepted.Stream, backend.Register);
        var fetched = await host.Session.CallAsync(LifecycleTargets.Describe, new DescribeTypeRequest(PoolRig.BuildEntry, "pool-fixture", Digest), PoolPluginJson.Default.DescribeTypeRequest, PoolPluginJson.Default.PluginTypeDescriptor).WaitAsync(HangGuard);
        backend.ReadFailure = new PoolCallException("backend_refused", "the backend refused the read");
        var refused = await Assert.ThrowsAsync<PoolCallException>(() => host.Session.CallAsync(LifecycleTargets.Describe, new DescribeTypeRequest(PoolRig.BuildEntry, "pool-fixture-bare", Digest), PoolPluginJson.Default.DescribeTypeRequest, PoolPluginJson.Default.PluginTypeDescriptor).WaitAsync(HangGuard));
        await host.EndAsync();
        await rig.Run!.WaitAsync(HangGuard);

        var lines = rig.Logs.Entries.Where(entry => entry.Category == typeof(PoolPluginFiles).FullName).ToList();

        fetched.Factory!.DisplayName.Should().Be("Pool fixture");
        refused.Code.Should().Be(PluginCallCodes.FilesUnavailable);
        lines.Should().Contain(line => line.Level == LogLevel.Information);
        lines.Should().Contain(line => line.Level == LogLevel.Warning);
        rig.Logs.Entries.Any(entry => (entry.Message + entry.Exception).Contains(rig.Token, StringComparison.Ordinal)).Should().BeFalse("no log line holds a secret");
        refused.Message.Should().NotContain(rig.Token);
    }

    [Fact]
    public async Task A_connection_aborted_before_the_hello_is_answered_is_retried_with_one_warning_and_a_second_dial()
    {
        await using var rig = await Rig.StartAsync();
        rig.Start();
        var first = await rig.Gateway.NextAsync();
        await first.AcceptAndAbortAsync();
        await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("250 ms", StringComparison.Ordinal)).WaitAsync(HangGuard);
        await rig.Time.WhenTimerCreated(Rig.FirstDelay).WaitAsync(HangGuard);
        var beforeRetry = rig.Logs.Entries;

        rig.Time.Advance(Rig.FirstDelay);
        var second = await rig.Gateway.NextAsync();
        var accepted = await rig.AcceptAsync(second, _ => null);
        await accepted.Stream.DisposeAsync();
        var exitCode = await rig.Run!.WaitAsync(HangGuard);

        beforeRetry.Count(entry => entry.Level == LogLevel.Warning).Should().Be(1);
        beforeRetry.Should().NotContain(entry => entry.Level >= LogLevel.Error);
        accepted.Result.Accepted.Should().BeTrue();
        exitCode.Should().Be(PoolHostExitCodes.SessionLost);
    }

    [Fact]
    public async Task A_session_over_a_socket_whose_peer_aborts_ends_as_a_lost_peer_without_an_error_line()
    {
        await using var gateway = await LoopbackPoolGateway.StartAsync();
        using var client = new ClientWebSocket();
        var dial = client.ConnectAsync(new Uri(gateway.Address, "/ws/pools/garage"), CancellationToken.None);
        var connection = await gateway.NextAsync();
        var server = await connection.AcceptAsync();
        await dial.WaitAsync(HangGuard);
        await using var pool = WebSocketStream.Create(client, WebSocketMessageType.Binary, PoolDeadlines.SocketClose);
        var logs = new RecordingLoggerFactory();
        await using var session = new PoolSession(pool, pool, new PoolSessionOptions(), new FakeTimeProvider(), logs.CreateLogger("session"));
        var run = session.RunAsync(CancellationToken.None);

        connection.Abort();

        (await run.WaitAsync(HangGuard)).Should().Be(PoolSessionEnd.PeerClosed);
        logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Error);
        await server.DisposeAsync();
        connection.Release();
    }

    [Fact]
    public async Task A_token_with_a_quote_and_a_comma_is_dialled_and_appears_in_no_exception_text_and_no_log_line()
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)) + "\"," + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        await using var rig = await Rig.StartAsync(token: token);
        rig.Start();
        var next = rig.Gateway.NextAsync();
        var first = await Task.WhenAny(next, rig.Run!).WaitAsync(HangGuard);
        var fault = rig.Run!.IsFaulted ? rig.Run.Exception!.ToString() : string.Empty;

        fault.Contains(rig.Token, StringComparison.Ordinal).Should().BeFalse("no exception text holds a secret");
        (first == next).Should().BeTrue("the dial reaches the gateway");
        var connection = await next;
        var accepted = await rig.AcceptAsync(connection, _ => null);
        await accepted.Stream.DisposeAsync();
        await rig.Run.WaitAsync(HangGuard);

        accepted.Result.Accepted.Should().BeTrue();
        (connection.Authorization == "Bearer " + rig.Token).Should().BeTrue("the dial carries the bearer token");
        rig.Logs.Entries.Any(entry => (entry.Message + entry.Exception).Contains(rig.Token, StringComparison.Ordinal)).Should().BeFalse("no log line holds a secret");
    }

    [Fact]
    public async Task The_ready_marker_exists_once_the_session_is_accepted_and_is_gone_when_it_has_ended()
    {
        await using var rig = await Rig.StartAsync(withReadyMarker: true);
        rig.Start();
        var accepted = await rig.AcceptAsync(await rig.Gateway.NextAsync(), _ => null);
        await using var host = rig.StartServerSession(accepted.Stream);
        await host.Session.CallAsync(PoolTargets.Ping, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolPingResponse).WaitAsync(HangGuard);
        await rig.Logs.WaitForAsync(entry => entry.Level == LogLevel.Information && entry.Message.Contains("accepted", StringComparison.Ordinal)).WaitAsync(HangGuard);

        var whileRunning = File.Exists(rig.ReadyFile);
        await host.EndAsync();
        await rig.Run!.WaitAsync(HangGuard);

        whileRunning.Should().BeTrue("the session is accepted and still runs");
        File.Exists(rig.ReadyFile).Should().BeFalse("the session has ended");
    }

    [Fact]
    public async Task The_ready_marker_is_not_there_while_the_handshake_is_refused_and_retried()
    {
        await using var rig = await Rig.StartAsync(withReadyMarker: true);
        rig.Start();
        await rig.AcceptAsync(await rig.Gateway.NextAsync(), _ => "pool_already_connected");
        await rig.Time.WhenTimerCreated(Rig.FirstDelay).WaitAsync(HangGuard);

        File.Exists(rig.ReadyFile).Should().BeFalse("no session was accepted");
    }

    private const int Unauthorized = 401;

    private sealed class Rig : IAsyncDisposable
    {
        public static readonly TimeSpan FirstDelay = TimeSpan.FromMilliseconds(250);
        public static readonly TimeSpan SecondDelay = TimeSpan.FromMilliseconds(500);
        public static readonly TimeSpan ThirdDelay = TimeSpan.FromMilliseconds(1000);

        private readonly CancellationTokenSource stop = new();
        private readonly PoolConnectSettings settings;
        private readonly FilesTestDirectory filesRoot;
        private IDisposable? siloActive;

        private Rig(LoopbackPoolGateway gateway, PoolConnectSettings settings, string token, FilesTestDirectory filesRoot)
        {
            this.filesRoot = filesRoot;
            Gateway = gateway;
            this.settings = settings;
            Token = token;
        }

        public LoopbackPoolGateway Gateway { get; }
        public string Token { get; }
        public ObservedTimeProvider Time { get; } = new();
        public FakeTimeProvider ServerTime { get; } = new();
        public RecordingLoggerFactory Logs { get; } = new();
        public ConnectedPoolHost? Host { get; private set; }
        public Task<int>? Run { get; private set; }
        public string ReadyFile => filesRoot.Combine("ready");

        public static async Task<Rig> StartAsync(string scheme = "ws", string basePath = "", bool listening = true, string? token = null, bool withReadyMarker = false)
        {
            var gateway = await LoopbackPoolGateway.StartAsync();
            var url = $"{scheme}://127.0.0.1:{gateway.Address.Port}{basePath}";
            if (!listening)
            {
                await gateway.DisposeAsync();
            }

            var filesRoot = new FilesTestDirectory();
            token ??= Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            var variables = new Dictionary<string, string>
            {
                [PoolConnectSettings.PoolIdVariable] = "garage",
                [PoolConnectSettings.UrlVariable] = url,
                [PoolConnectSettings.TokenVariable] = token,
                [PoolConnectSettings.FilesDirectoryVariable] = filesRoot.Root,
                [PoolSiloEndpointSettings.SiloPortVariable] = "11111",
                [PoolSiloEndpointSettings.GatewayPortVariable] = "30000",
            };
            if (withReadyMarker)
            {
                variables[PoolConnectSettings.ReadyFileVariable] = filesRoot.Combine("ready");
            }

            PoolConnectSettings.TryRead(name => variables.GetValueOrDefault(name), _ => null, out var settings, out var error).Should().BeTrue(error);
            return new Rig(gateway, settings!, token, filesRoot);
        }

        public void Start()
        {
            var bound = new PoolExitBound(new FakeTimeProvider(), _ => { }, TextWriter.Null);
            var directory = settings.FilesDirectory;
            directory.Prepare();
            var readiness = new PoolReadiness(settings.ReadyMarker);
            siloActive = readiness.SiloActive();
            var runner = new PoolHostRunner(Time, Logs, bound, filesDirectory: directory, readiness: readiness);
            Host = new ConnectedPoolHost(settings, Time, Logs, runner, new ReconnectBackoff(nextUnitSample: () => 0.5));
            Run = Host.RunAsync(stop.Token);
        }

        public Task StopAsync() => stop.CancelAsync();

        public async Task<(WebSocketStream Stream, PoolHandshakeResult Result)> AcceptAsync(LoopbackPoolConnection connection, Func<PoolHello, string?> admit)
        {
            var stream = await connection.AcceptAsync();
            var result = await PoolHandshake.AcceptAsync(stream, stream, PoolBuild.Current, 5, admit, ServerTime, CancellationToken.None).WaitAsync(HangGuard);
            if (!result.Accepted)
            {
                await stream.DisposeAsync();
            }

            return (stream, result);
        }

        public ServerSession StartServerSession(Stream stream, Action<PoolSession>? register = null) => new(stream, ServerTime, register);

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            siloActive?.Dispose();
            if (Run is not null)
            {
                await Run.WaitAsync(HangGuard);
            }

            await Gateway.DisposeAsync();
            stop.Dispose();
            filesRoot.Dispose();
        }
    }

    private sealed class ServerSession : IAsyncDisposable
    {
        private readonly CancellationTokenSource end = new();
        private readonly Stream stream;
        private readonly Task<PoolSessionEnd> run;

        public ServerSession(Stream stream, TimeProvider time, Action<PoolSession>? register = null)
        {
            this.stream = stream;
            Session = new PoolSession(stream, stream, new PoolSessionOptions(), time, NullLogger.Instance);
            register?.Invoke(Session);
            run = Session.RunAsync(end.Token);
        }

        public PoolSession Session { get; }

        public async Task EndAsync()
        {
            await end.CancelAsync();
            await run.WaitAsync(HangGuard);
            await stream.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await end.CancelAsync();
            await run.WaitAsync(HangGuard);
            await Session.DisposeAsync();
            end.Dispose();
        }
    }
}
