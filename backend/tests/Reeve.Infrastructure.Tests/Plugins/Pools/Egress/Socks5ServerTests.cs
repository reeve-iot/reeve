using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

public sealed class Socks5ServerTests
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    private sealed class ServerRig : IAsyncDisposable
    {
        private readonly ILoggerFactory loggers;

        private ServerRig(int maxPending, int maxPendingPerSource)
        {
            Time = new ObservedTimeProvider();
            Logs = new RecordingLoggerProvider();
            loggers = LoggerFactory.Create(builder => builder.AddProvider(Logs));
            Server = new Socks5Server(Authority, IPAddress.Loopback, 0, HandshakeTimeout, maxPending, maxPendingPerSource, Time, loggers.CreateLogger<Socks5Server>());
        }

        public ObservedTimeProvider Time { get; }

        public RecordingLoggerProvider Logs { get; }

        public FakeSocks5Authority Authority { get; } = new();

        public Socks5Server Server { get; }

        public FakeSocks5Session Session => Authority.Session;

        public static async Task<ServerRig> StartAsync(int maxPending = 16, int? maxPendingPerSource = null)
        {
            var rig = new ServerRig(maxPending, maxPendingPerSource ?? maxPending);
            await rig.Server.StartAsync();
            return rig;
        }

        public Task<SocksClient> ClientAsync() => SocksClient.ConnectAsync(Server.EndPoint);

        public async Task<SocksClient> RequestAsync(string host = "target.example.test", int port = 443, byte command = 1)
        {
            var client = await ClientAsync();
            try
            {
                (await client.AuthenticateAsync(FakeSocks5Authority.Username, FakeSocks5Authority.Password)).Should().Be(0);
                await client.RequestAsync(host, port, command);
                return client;
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
        }

        public async Task<SocksClient> RequestWithoutReplyAsync()
        {
            var client = await ClientAsync();
            try
            {
                (await client.AuthenticateAsync(FakeSocks5Authority.Username, FakeSocks5Authority.Password)).Should().Be(0);
                await client.SendAsync([5, 1, 0, 1, 192, 0, 2, 1, 1, 0xBB]);
                return client;
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
        }

        public async Task WrongAttemptAsync()
        {
            await using var wrong = await ClientAsync();
            (await wrong.AuthenticateAsync(FakeSocks5Authority.Username, "other")).Should().Be(1);
            (await wrong.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        }

        public async Task AssertIdleAsync()
        {
            await Awaited.For(Server.WhenIdleAsync(), "the server to close every connection");
            Server.OpenConnections.Should().Be(0);
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync();
            loggers.Dispose();
        }
    }

    [Fact]
    public async Task A_silent_connection_is_closed_at_the_deadline_and_gives_its_pending_slot_back()
    {
        await using var rig = await ServerRig.StartAsync(maxPending: 1);
        await using var silent = await rig.ClientAsync();
        await rig.Time.WaitForTimerAsync(HandshakeTimeout);
        await using var past = await rig.ClientAsync();

        (await past.ReadToEndAsync("the end of the connection past the limit")).Should().BeEmpty();
        rig.Time.Advance(HandshakeTimeout);
        (await silent.ReadToEndAsync("the end of the silent connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();

        await using var next = await rig.ClientAsync();
        await next.SendAsync([5, 1, 2]);
        (await next.ReadExactlyAsync(2, "the method selection")).Should().Equal(5, 2);
    }

    [Fact]
    public async Task A_source_that_holds_all_of_its_places_is_refused_while_the_listener_has_room_and_gets_one_back_at_the_deadline()
    {
        await using var rig = await ServerRig.StartAsync(maxPending: 16, maxPendingPerSource: 1);
        await using var silent = await rig.ClientAsync();
        await rig.Time.WaitForTimerAsync(HandshakeTimeout);
        await using var past = await rig.ClientAsync();

        (await past.ReadToEndAsync("the end of the connection past the source's places")).Should().BeEmpty();
        rig.Logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning)
            .Which.Message.Should().Be($"The egress proxy on {rig.Server.EndPoint} is refusing connections from {IPAddress.Loopback}: 1 handshakes are pending from it");
        rig.Time.Advance(HandshakeTimeout);
        (await silent.ReadToEndAsync("the end of the silent connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();

        await using var next = await rig.ClientAsync();
        await next.SendAsync([5, 1, 2]);
        (await next.ReadExactlyAsync(2, "the method selection")).Should().Equal(5, 2);
    }

    [Fact]
    public async Task The_places_of_one_source_address_do_not_count_against_another_address()
    {
        var other = IPAddress.Parse("127.0.0.2");
        using (var probe = new Socket(SocketType.Stream, ProtocolType.Tcp))
        {
            try
            {
                probe.Bind(new IPEndPoint(other, 0));
            }
            catch (SocketException exception)
            {
                Assert.Skip($"This platform does not bind {other}: {exception.SocketErrorCode}.");
            }
        }

        await using var rig = await ServerRig.StartAsync(maxPending: 16, maxPendingPerSource: 2);
        await using var first = await ConnectFromAsync(rig.Server.EndPoint, other);
        await using var second = await ConnectFromAsync(rig.Server.EndPoint, other);
        await rig.Time.WaitForTimerAsync(HandshakeTimeout, 2);
        await using var past = await ConnectFromAsync(rig.Server.EndPoint, other);

        (await past.ReadToEndAsync("the end of the connection past the places of the other address")).Should().BeEmpty();
        await using var loopback = await rig.ClientAsync();
        await loopback.SendAsync([5, 1, 2]);

        (await loopback.ReadExactlyAsync(2, "the method selection")).Should().Equal(5, 2);
    }

    private static async Task<SocksClient> ConnectFromAsync(IPEndPoint server, IPAddress source)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            socket.Bind(new IPEndPoint(source, 0));
            await Awaited.For(socket.ConnectAsync(server, TestContext.Current.CancellationToken).AsTask(), $"a connection from {source} to {server}");
            return new SocksClient(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    [Fact]
    public async Task The_pending_slot_is_given_back_when_the_handshake_fails_or_ends_with_a_reply()
    {
        await using var rig = await ServerRig.StartAsync(maxPending: 1);
        rig.Session.Admits = false;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await using var refused = await rig.RequestAsync();
            refused.Reply.Should().Be(Socks5Reply.NotAllowed);
            (await refused.ReadToEndAsync("the end of the refused connection")).Should().BeEmpty();
            await rig.AssertIdleAsync();
        }

        await using var wrong = await rig.ClientAsync();
        (await wrong.AuthenticateAsync(FakeSocks5Authority.Username, "other")).Should().Be(1);
        (await wrong.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
        await using var garbage = await rig.ClientAsync();
        await garbage.SendAsync([9, 9]);
        (await garbage.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
        await using var healthy = await rig.RequestAsync();
        healthy.Reply.Should().Be(Socks5Reply.NotAllowed);
    }

    [Fact]
    public async Task The_pending_slot_is_given_back_once_the_reply_is_written_so_a_relay_does_not_hold_it()
    {
        await using var target = new LoopbackTarget();
        await using var rig = await ServerRig.StartAsync(maxPending: 1);
        rig.Session.Dial = (_, _, token) => FakeSocks5Session.ConnectTo(target.EndPoint, token);
        await using var first = await rig.RequestAsync();
        await Awaited.For(rig.Session.ConnectedSignal.Task, "the first connection to be handed over");
        await using var second = await rig.RequestAsync();

        first.Reply.Should().Be(Socks5Reply.Succeeded);
        second.Reply.Should().Be(Socks5Reply.Succeeded);
        rig.Server.OpenConnections.Should().Be(2);
    }

    [Fact]
    public async Task The_handshake_deadline_does_not_end_a_dial_that_is_still_running()
    {
        await using var rig = await ServerRig.StartAsync();
        var dialing = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Session.Dial = async (_, _, token) =>
        {
            dialing.SetResult(token);
            await finish.Task;
            return Socks5Dial.Failed(Socks5Reply.HostUnreachable);
        };

        try
        {
            await using var client = await rig.ClientAsync();
            (await client.AuthenticateAsync(FakeSocks5Authority.Username, FakeSocks5Authority.Password)).Should().Be(0);
            await client.SendAsync([5, 1, 0, 1, 192, 0, 2, 1, 1, 0xBB]);
            var token = await Awaited.For(dialing.Task, "the dial to start");

            rig.Time.Advance(HandshakeTimeout);
            finish.SetResult();

            token.IsCancellationRequested.Should().BeFalse();
            (await client.ReadExactlyAsync(10, "the reply to the request"))[1].Should().Be((byte)Socks5Reply.HostUnreachable);
            (await client.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
            await rig.AssertIdleAsync();
            rig.Session.Exits.Should().Be(rig.Session.Enters).And.Be(1);
        }
        finally
        {
            finish.TrySetResult();
        }
    }

    [Fact]
    public async Task The_target_of_a_relay_carries_tcp_keepalive()
    {
        await using var target = new LoopbackTarget();
        await using var rig = await ServerRig.StartAsync();
        Socket? dialed = null;
        rig.Session.Dial = async (_, _, token) =>
        {
            var dial = await FakeSocks5Session.ConnectTo(target.EndPoint, token);
            dialed = dial.Socket;
            return dial;
        };
        await using var client = await rig.RequestAsync();
        client.Reply.Should().Be(Socks5Reply.Succeeded);

        dialed.Should().NotBeNull();
        dialed!.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive).Should().NotBe(0);
        dialed.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime).Should().Be(Socks5Keepalive.IdleSeconds);
        dialed.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval).Should().Be(Socks5Keepalive.IntervalSeconds);
        dialed.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount).Should().Be(Socks5Keepalive.Probes);
    }

    [Fact]
    public async Task A_reply_that_cannot_be_written_closes_the_target_and_gives_the_entry_back_without_a_connected_call()
    {
        await using var target = new LoopbackTarget();
        await using var rig = await ServerRig.StartAsync();
        Socket? dialed = null;
        var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Session.Dial = async (_, _, token) =>
        {
            using var registration = token.Register(() => stopRequested.TrySetResult());
            dialing.SetResult();
            await Awaited.For(stopRequested.Task, "the stop to reach the dial");
            var dial = await FakeSocks5Session.ConnectTo(target.EndPoint, CancellationToken.None);
            dialed = dial.Socket;
            return dial;
        };
        await using var client = await rig.ClientAsync();
        (await client.AuthenticateAsync(FakeSocks5Authority.Username, FakeSocks5Authority.Password)).Should().Be(0);
        await client.SendAsync([5, 1, 0, 1, 192, 0, 2, 1, 1, 0xBB]);
        await Awaited.For(dialing.Task, "the dial to start");

        await Awaited.For(rig.Server.StopAsync(TestContext.Current.CancellationToken), "the server to stop");

        (await client.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        rig.Session.ConnectedCalls.Should().Be(0);
        rig.Session.EndedCalls.Should().Be(0);
        rig.Session.Exits.Should().Be(rig.Session.Enters).And.Be(1);
        dialed.Should().NotBeNull();
        dialed!.SafeHandle.IsClosed.Should().BeTrue();
    }

    [Fact]
    public async Task Wrong_credentials_are_warned_about_once_per_interval_with_the_attempts_counted()
    {
        await using var rig = await ServerRig.StartAsync();
        var warnings = () => rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message).ToList();

        await rig.WrongAttemptAsync();
        await rig.WrongAttemptAsync();
        await rig.WrongAttemptAsync();
        rig.Time.Advance(Socks5WrongCredentialsLog.Interval - TimeSpan.FromSeconds(1));
        await rig.WrongAttemptAsync();
        var inside = warnings();
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.WrongAttemptAsync();

        inside.Should().Equal($"A SOCKS5 client presented credentials that match no running binding on {rig.Server.EndPoint}; 1 since the previous line.");
        warnings().Should().Equal(
            $"A SOCKS5 client presented credentials that match no running binding on {rig.Server.EndPoint}; 1 since the previous line.",
            $"A SOCKS5 client presented credentials that match no running binding on {rig.Server.EndPoint}; 4 since the previous line.");
    }

    [Fact]
    public async Task Refusing_connections_at_the_pending_limit_is_warned_about_once_per_throttle_period()
    {
        await using var rig = await ServerRig.StartAsync(maxPending: 1);
        await using var holder = await rig.ClientAsync();
        await rig.Time.WaitForTimerAsync(HandshakeTimeout);

        for (var refusal = 0; refusal < 3; refusal++)
        {
            await using var over = await rig.ClientAsync();
            (await over.ReadToEndAsync("the end of a refused connection")).Should().BeEmpty();
        }

        var refusing = $"The egress proxy on {rig.Server.EndPoint} is refusing connections: 1 handshakes are pending";
        rig.Logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Which.Message.Should().Be(refusing);
        rig.Time.Advance(HandshakeTimeout);
        (await holder.ReadToEndAsync("the end of the holding connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
        await using var again = await rig.ClientAsync();
        await rig.Time.WaitForTimerAsync(HandshakeTimeout, 2);
        await using var overAgain = await rig.ClientAsync();
        (await overAgain.ReadToEndAsync("the end of a refused connection inside the period")).Should().BeEmpty();

        rig.Logs.Entries.Count(entry => entry.Level == LogLevel.Warning).Should().Be(1);
        rig.Time.Advance(Socks5WrongCredentialsLog.Interval);
        (await again.ReadToEndAsync("the end of the holding connection after the period")).Should().BeEmpty();
        await rig.AssertIdleAsync();
        await using var holderAfterPeriod = await rig.ClientAsync();
        await rig.Time.WaitForTimerAsync(HandshakeTimeout, 3);
        await using var afterPeriod = await rig.ClientAsync();
        (await afterPeriod.ReadToEndAsync("the end of a refused connection after the period")).Should().BeEmpty();

        rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message)
            .Should().Equal(refusing, refusing);
    }

    [Fact]
    public async Task A_socket_that_arrives_after_the_session_closed_is_disposed_without_a_reply_or_a_connected_call()
    {
        await using var target = new LoopbackTarget();
        await using var rig = await ServerRig.StartAsync();
        Socket? dialed = null;
        var dialing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closedSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Session.Dial = async (_, _, token) =>
        {
            using var registration = token.Register(() => closedSeen.TrySetResult());
            dialing.SetResult();
            await release.Task;
            var dial = await FakeSocks5Session.ConnectTo(target.EndPoint, CancellationToken.None);
            dialed = dial.Socket;
            return dial;
        };

        try
        {
            await using var client = await rig.RequestWithoutReplyAsync();
            await Awaited.For(dialing.Task, "the dial to start");
            await rig.Session.CloseAsync();
            await Awaited.For(closedSeen.Task, "the close to reach the dial");
            release.SetResult();

            (await client.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
            await rig.AssertIdleAsync();
            rig.Session.ConnectedCalls.Should().Be(0);
            rig.Session.EndedCalls.Should().Be(0);
            rig.Session.Exits.Should().Be(rig.Session.Enters).And.Be(1);
            dialed.Should().NotBeNull();
            dialed!.SafeHandle.IsClosed.Should().BeTrue();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Closing_the_session_during_the_dial_ends_the_connection_without_a_reply()
    {
        await using var rig = await ServerRig.StartAsync();
        var dialing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Session.Dial = async (_, _, token) =>
        {
            dialing.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Socks5Dial.Failed(Socks5Reply.HostUnreachable);
        };
        await using var client = await rig.ClientAsync();
        (await client.AuthenticateAsync(FakeSocks5Authority.Username, FakeSocks5Authority.Password)).Should().Be(0);
        await client.SendAsync([5, 1, 0, 1, 192, 0, 2, 1, 1, 0xBB]);
        await Awaited.For(dialing.Task, "the dial to start");

        await rig.Session.CloseAsync();

        (await client.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
        rig.Session.Exits.Should().Be(1);
    }

    [Theory]
    [InlineData((int)Socks5Entry.Full)]
    [InlineData((int)Socks5Entry.Closed)]
    public async Task A_session_that_lets_no_connection_in_is_answered_with_a_general_failure(int entry)
    {
        await using var rig = await ServerRig.StartAsync();
        rig.Session.Entry = (Socks5Entry)entry;

        await using var client = await rig.RequestAsync();

        client.Reply.Should().Be(Socks5Reply.GeneralFailure);
        (await client.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
        rig.Session.Exits.Should().Be(0);
        rig.Session.Hosts.Should().BeEmpty();
    }

    [Theory]
    [InlineData((int)Socks5Reply.NotAllowed)]
    [InlineData((int)Socks5Reply.NetworkUnreachable)]
    [InlineData((int)Socks5Reply.HostUnreachable)]
    [InlineData((int)Socks5Reply.ConnectionRefused)]
    public async Task A_failed_dial_is_answered_with_its_reply_and_gives_the_entry_back(int replyCode)
    {
        var reply = (Socks5Reply)replyCode;
        await using var rig = await ServerRig.StartAsync();
        rig.Session.Dial = (_, _, _) => Task.FromResult(Socks5Dial.Failed(reply));

        await using var client = await rig.RequestAsync();

        client.Reply.Should().Be(reply);
        (await client.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
        rig.Session.Enters.Should().Be(1);
        rig.Session.Exits.Should().Be(1);
        rig.Session.ConnectedCalls.Should().Be(0);
        rig.Session.EndedCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_command_other_than_connect_never_reaches_the_session()
    {
        await using var rig = await ServerRig.StartAsync();

        await using var client = await rig.RequestAsync(command: 3);

        client.Reply.Should().Be(Socks5Reply.CommandNotSupported);
        await rig.AssertIdleAsync();
        rig.Session.Enters.Should().Be(0);
        rig.Session.Hosts.Should().BeEmpty();
    }

    [Fact]
    public async Task The_host_reaches_the_session_exactly_as_the_client_wrote_it()
    {
        await using var rig = await ServerRig.StartAsync();

        await using var client = await rig.RequestAsync("Mixed-Case.Example.test.");

        rig.Session.Hosts.Should().Equal("Mixed-Case.Example.test.");
    }

    [Fact]
    public async Task Every_entry_is_given_back_exactly_once_after_a_relay_ends_and_the_session_is_told_the_bytes()
    {
        await using var target = new LoopbackTarget();
        await using var rig = await ServerRig.StartAsync();
        rig.Session.Dial = (_, _, token) => FakeSocks5Session.ConnectTo(target.EndPoint, token);
        await using var client = await rig.RequestAsync();
        client.Reply.Should().Be(Socks5Reply.Succeeded);

        await client.SendAsync(Encoding.ASCII.GetBytes("12345"));
        (await client.ReadExactlyAsync(5, "the echo")).Should().Equal(Encoding.ASCII.GetBytes("12345"));
        client.ShutdownSend();
        (await client.ReadToEndAsync("the end of the relay")).Should().BeEmpty();
        await rig.AssertIdleAsync();

        (await Awaited.For(rig.Session.EndedWith.Task, "the session to be told the relay ended")).Should().Be((5L, 5L));
        rig.Session.Enters.Should().Be(1);
        rig.Session.Exits.Should().Be(1);
        rig.Session.ConnectedCalls.Should().Be(1);
        rig.Session.EndedCalls.Should().Be(1);
    }

    [Fact]
    public async Task An_unexpected_failure_closes_only_its_connection_and_is_logged_once()
    {
        await using var rig = await ServerRig.StartAsync();
        var fail = true;
        rig.Session.OnAdmit = () =>
        {
            if (fail)
            {
                throw new InvalidOperationException("detail that must stay out of the answer");
            }
        };

        await using var failing = await rig.ClientAsync();
        (await failing.AuthenticateAsync(FakeSocks5Authority.Username, FakeSocks5Authority.Password)).Should().Be(0);
        await failing.SendAsync([5, 1, 0, 1, 192, 0, 2, 1, 1, 0xBB]);
        (await failing.ReadToEndAsync("the end of the failed connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
        fail = false;
        await using var healthy = await rig.RequestAsync();

        healthy.Reply.Should().Be(Socks5Reply.HostUnreachable);
        (await healthy.ReadToEndAsync("the end of the healthy connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
        rig.Logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Error);
        rig.Session.Enters.Should().Be(2);
        rig.Session.Exits.Should().Be(2);
    }

    [Fact]
    public async Task Stopping_closes_open_connections_and_waits_for_them()
    {
        await using var target = new LoopbackTarget();
        await using var rig = await ServerRig.StartAsync();
        rig.Session.Dial = (_, _, token) => FakeSocks5Session.ConnectTo(target.EndPoint, token);
        await using var relayed = await rig.RequestAsync();
        await using var silent = await rig.ClientAsync();
        await rig.Time.WaitForTimerAsync(HandshakeTimeout, 3);
        rig.Server.OpenConnections.Should().Be(2);

        await Awaited.For(rig.Server.StopAsync(TestContext.Current.CancellationToken), "the server to stop");

        rig.Server.OpenConnections.Should().Be(0);
        (await relayed.ReadToEndAsync("the end of the relay")).Should().BeEmpty();
        (await silent.ReadToEndAsync("the end of the silent connection")).Should().BeEmpty();
        rig.Session.Exits.Should().Be(rig.Session.Enters);
    }

    [Fact]
    public async Task A_stop_that_is_asked_again_or_disposed_afterwards_changes_nothing()
    {
        await using var rig = await ServerRig.StartAsync();

        await Awaited.For(rig.Server.StopAsync(TestContext.Current.CancellationToken), "the server to stop");
        await Awaited.For(rig.Server.StopAsync(TestContext.Current.CancellationToken), "the server to stop again");
        await rig.Server.DisposeAsync();
        await rig.Server.DisposeAsync();

        var restart = () => rig.Server.StartAsync();
        await restart.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_server_that_was_never_started_has_no_end_point_and_disposes_safely()
    {
        var server = new Socks5Server(
            new FakeSocks5Authority(), IPAddress.Loopback, 0, HandshakeTimeout, 4, 4, TimeProvider.System,
            NullLogger.Instance);

        var endPoint = () => server.EndPoint;

        endPoint.Should().Throw<InvalidOperationException>();
        await server.StopAsync(TestContext.Current.CancellationToken);
        await server.DisposeAsync();
        await server.DisposeAsync();
        server.OpenConnections.Should().Be(0);
    }

    [Fact]
    public async Task A_stop_that_is_cancelled_stops_waiting_but_not_the_stop()
    {
        await using var rig = await ServerRig.StartAsync();
        var dialing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Session.Dial = async (_, _, _) =>
        {
            dialing.SetResult();
            await release.Task;
            return Socks5Dial.Failed(Socks5Reply.HostUnreachable);
        };

        try
        {
            await using var client = await rig.RequestWithoutReplyAsync();
            await Awaited.For(dialing.Task, "the dial to start");
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();

            var waiting = rig.Server.StopAsync(cancelled.Token);

            var failure = await Record.ExceptionAsync(() => Awaited.For(waiting, "the cancelled wait to end"));
            failure.Should().BeAssignableTo<OperationCanceledException>();
            var stop = rig.Server.StopAsync(TestContext.Current.CancellationToken);
            stop.IsCompleted.Should().BeFalse("a connection is still open");
            rig.Server.OpenConnections.Should().Be(1);
            release.SetResult();
            await Awaited.For(stop, "the stop to finish");
            rig.Server.OpenConnections.Should().Be(0);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task A_start_raced_with_a_stop_never_leaves_a_listener_bound()
    {
        for (var round = 0; round < 25; round++)
        {
            await using var server = new Socks5Server(
                new FakeSocks5Authority(), IPAddress.Loopback, 0, HandshakeTimeout, 4, 4, TimeProvider.System, NullLogger.Instance);
            var start = Task.Run(() => server.StartAsync(), TestContext.Current.CancellationToken);
            var stop = Task.Run(() => server.StopAsync(TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);

            var startFailure = await Record.ExceptionAsync(() => Awaited.For(start, "the start to return"));
            await Awaited.For(stop, "the stop to finish");

            if (startFailure is not null)
            {
                startFailure.Should().BeOfType<InvalidOperationException>();
            }
            else
            {
                using var probe = new Socket(SocketType.Stream, ProtocolType.Tcp);
                var connect = async () => await probe.ConnectAsync(server.EndPoint, TestContext.Current.CancellationToken);
                (await connect.Should().ThrowAsync<SocketException>()).Which.SocketErrorCode.Should().Be(SocketError.ConnectionRefused);
            }
        }
    }

    [Fact]
    public async Task Stopping_right_after_the_start_ends_the_accept_loop_cleanly()
    {
        for (var round = 0; round < 25; round++)
        {
            await using var rig = await ServerRig.StartAsync();

            await Awaited.For(rig.Server.StopAsync(TestContext.Current.CancellationToken), "the server to stop");
        }
    }

    [Fact]
    public async Task The_listener_is_bound_to_loopback_on_a_port_the_system_chose()
    {
        await using var rig = await ServerRig.StartAsync();

        rig.Server.EndPoint.Address.Should().Be(IPAddress.Loopback);
        rig.Server.EndPoint.Port.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task The_listener_is_bound_to_the_address_it_was_given()
    {
        await using var server = new Socks5Server(
            new FakeSocks5Authority(), IPAddress.Any, 0, HandshakeTimeout, 4, 4, TimeProvider.System, NullLogger.Instance);
        await server.StartAsync();

        server.EndPoint.Address.Should().Be(IPAddress.Any);
        server.EndPoint.Port.Should().BeGreaterThan(0);
        using var probe = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await probe.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.EndPoint.Port), TestContext.Current.CancellationToken);
        probe.Connected.Should().BeTrue();
    }
}
