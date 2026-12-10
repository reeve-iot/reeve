using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

public sealed class PoolEgressProxyTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private const string TargetHost = "target.example.test";

    [Fact]
    public async Task A_client_that_offers_only_no_authentication_is_refused()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        await using var client = await rig.RawClientAsync();

        await client.SendAsync([5, 1, 0]);

        (await client.ReadExactlyAsync(2, "the method selection")).Should().Equal(5, 0xFF);
        (await client.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task A_client_that_offers_no_authentication_and_a_password_gets_the_password_method()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        await using var client = await rig.RawClientAsync();

        await client.SendAsync([5, 2, 0, 2]);

        (await client.ReadExactlyAsync(2, "the method selection")).Should().Equal(5, 2);
    }

    [Fact]
    public async Task Wrong_credentials_are_refused_and_reach_nothing()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var instance = rig.Open(TargetHost);
        await using var client = await rig.RawClientAsync();

        var status = await client.AuthenticateAsync(instance.Credentials.Username, instance.Credentials.Password + "x");

        status.Should().Be(1);
        (await client.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
        var warning = rig.Logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Subject;
        (warning.Message.Contains(instance.Credentials.Username) || warning.Message.Contains(instance.Credentials.Password)).Should().BeFalse("a log line carries no credentials");
        rig.Logs.Entries.Any(entry => entry.Message.Contains(instance.Credentials.Username)
            || entry.Message.Contains(instance.Credentials.Password)).Should().BeFalse("no log line carries credentials");
        rig.ResolveCalls.Should().Be(0);
        await rig.Target.ProbeAsync();
    }

    [Fact]
    public async Task A_connect_inside_the_grant_reaches_the_target_and_clears_its_open_alert()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var instance = rig.Open("*.example.test");
        var alert = EgressAlertFingerprint.TryCreate("plugin", instance.InstanceId, TargetHost, rig.Target.Port)!;
        rig.Alerts.MarkOpen(alert);

        await using var client = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port);

        client.Reply.Should().Be(Socks5Reply.Succeeded);
        await client.SendAsync(Encoding.ASCII.GetBytes("ping"));
        (await client.ReadExactlyAsync(4, "the echo")).Should().Equal(Encoding.ASCII.GetBytes("ping"));
        rig.Blocked.Signals.Should().BeEmpty();
        client.ShutdownSend();
        (await client.ReadToEndAsync("the end of the relay")).Should().BeEmpty();
        await rig.AssertIdleAsync();
        rig.Alerts.Contains(alert).Should().BeFalse();
    }

    [Fact]
    public async Task A_connect_to_a_host_outside_the_grant_is_refused_and_recorded()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var instance = rig.Open("*.example.test");

        await using var client = await rig.ConnectAsync(instance, "elsewhere.invalid", rig.Target.Port);

        client.Reply.Should().Be(Socks5Reply.NotAllowed);
        (await client.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        var signal = rig.Blocked.Signals.Should().ContainSingle().Subject;
        signal.Reason.Should().Be("PluginHostNotAllowlisted");
        signal.Host.Should().Be("elsewhere.invalid");
        signal.Port.Should().Be(rig.Target.Port);
        signal.PluginInstanceId.Should().Be(instance.InstanceId);
        signal.PluginTypeId.Should().Be(EgressProxyRig.PluginType);
        rig.ResolveCalls.Should().Be(0);
        await rig.AssertIdleAsync();
        await rig.Target.ProbeAsync();
    }

    [Fact]
    public async Task Data_sent_with_a_refused_request_reaches_no_target()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var instance = rig.Open("*.example.test");

        await using var client = await rig.ConnectAsync(
            instance, "elsewhere.invalid", rig.Target.Port, trailing: Encoding.ASCII.GetBytes("GET / HTTP/1.1"));

        client.Reply.Should().Be(Socks5Reply.NotAllowed);
        (await client.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
        await rig.Target.ProbeAsync();
    }

    [Fact]
    public async Task A_granted_name_that_resolves_to_a_closed_address_is_refused_and_recorded()
    {
        await using var rig = await EgressProxyRig.StartAsync(allowLoopback: false);
        var instance = rig.Open(TargetHost);

        await using var client = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port);

        client.Reply.Should().Be(Socks5Reply.NotAllowed);
        var signal = rig.Blocked.Signals.Should().ContainSingle().Subject;
        signal.Reason.Should().Be(nameof(SsrfBlockReason.BlockedPrivateIp));
        signal.ResolvedIp.Should().Be("127.0.0.1");
        signal.Host.Should().Be(TargetHost);
        signal.PluginInstanceId.Should().Be(instance.InstanceId);
        rig.ResolveCalls.Should().Be(1);
        await rig.AssertIdleAsync();
        await rig.Target.ProbeAsync();
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("[::ffff:127.0.0.1]")]
    [InlineData("169.254.169.254")]
    public async Task An_address_literal_is_checked_without_resolution(string literal)
    {
        await using var rig = await EgressProxyRig.StartAsync(allowLoopback: false);
        var instance = rig.Open("*");

        await using var client = await rig.ConnectAsync(instance, literal, rig.Target.Port);

        client.Reply.Should().Be(Socks5Reply.NotAllowed);
        rig.ResolveCalls.Should().Be(0);
        var signal = rig.Blocked.Signals.Should().ContainSingle().Subject;
        signal.Reason.Should().Be(nameof(SsrfBlockReason.BlockedPrivateIp));
        signal.ResolvedIp.Should().NotBeNull();
        await rig.AssertIdleAsync();
        await rig.Target.ProbeAsync();
    }

    [Fact]
    public async Task A_name_that_does_not_resolve_answers_host_unreachable_and_is_recorded()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        rig.Resolve = (_, _) => Task.FromResult<IPAddress[]>([]);
        var instance = rig.Open(TargetHost);

        await using var client = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port);

        client.Reply.Should().Be(Socks5Reply.HostUnreachable);
        var signal = rig.Blocked.Signals.Should().ContainSingle().Subject;
        signal.Reason.Should().Be(nameof(SsrfBlockReason.DnsUnresolvable));
        signal.ResolvedIp.Should().BeNull();
        signal.Host.Should().Be(TargetHost);
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task A_name_whose_lookup_fails_with_host_not_found_answers_host_unreachable_and_records_nothing()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        rig.Resolve = (_, _) => throw new SocketException((int)SocketError.HostNotFound);
        var instance = rig.Open(TargetHost);

        await using var client = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port);

        client.Reply.Should().Be(Socks5Reply.HostUnreachable);
        rig.Blocked.Signals.Should().BeEmpty();
        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
        await rig.AssertIdleAsync();
    }

    [Theory]
    [InlineData(SocketError.NetworkUnreachable, (int)Socks5Reply.NetworkUnreachable)]
    [InlineData(SocketError.ConnectionRefused, (int)Socks5Reply.ConnectionRefused)]
    [InlineData(SocketError.TimedOut, (int)Socks5Reply.HostUnreachable)]
    [InlineData(SocketError.HostUnreachable, (int)Socks5Reply.HostUnreachable)]
    public async Task A_socket_failure_of_the_connect_is_mapped_to_its_reply(SocketError error, int expectedReply)
    {
        await using var rig = await EgressProxyRig.StartAsync();
        rig.Resolve = (_, _) => throw new SocketException((int)error);
        var instance = rig.Open(TargetHost);

        await using var client = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port);

        client.Reply.Should().Be((Socks5Reply)expectedReply);
        rig.Blocked.Signals.Should().BeEmpty();
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task A_target_that_refuses_the_connection_answers_connection_refused()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var instance = rig.Open(TargetHost);
        using var closed = new ClosedPort();

        await using var client = await rig.ConnectAsync(instance, TargetHost, closed.Port);

        client.Reply.Should().Be(Socks5Reply.ConnectionRefused);
        rig.Blocked.Signals.Should().BeEmpty();
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task A_bind_request_answers_command_not_supported()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var instance = rig.Open("*.example.test");

        await using var client = await rig.ConnectAsync(instance, "elsewhere.invalid", rig.Target.Port, command: 2);

        client.Reply.Should().Be(Socks5Reply.CommandNotSupported);
        (await client.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        rig.Blocked.Signals.Should().BeEmpty();
        rig.ResolveCalls.Should().Be(0);
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task A_client_that_stays_silent_is_closed_at_the_handshake_timeout()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        await using var client = await rig.RawClientAsync();
        await rig.Time.WaitForTimerAsync(PoolEgressLimits.HandshakeTimeout);
        rig.Proxy.OpenConnections.Should().Be(1);

        rig.Time.Advance(PoolEgressLimits.HandshakeTimeout);

        (await client.ReadToEndAsync("the end of the silent connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task A_client_that_stalls_after_authenticating_is_closed_at_the_handshake_timeout()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var instance = rig.Open(TargetHost);
        await using var client = await rig.RawClientAsync();
        (await client.AuthenticateAsync(instance.Credentials.Username, instance.Credentials.Password)).Should().Be(0);
        await rig.Time.WaitForTimerAsync(PoolEgressLimits.HandshakeTimeout);

        rig.Time.Advance(PoolEgressLimits.HandshakeTimeout);

        (await client.ReadToEndAsync("the end of the stalled connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task A_dial_that_outlasts_a_connect_timeout_equal_to_the_handshake_timeout_answers_host_unreachable()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var resolving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Resolve = async (_, token) =>
        {
            resolving.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return [];
        };
        var instance = rig.Open(TargetHost);
        await using var client = await rig.RawClientAsync();
        (await client.AuthenticateAsync(instance.Credentials.Username, instance.Credentials.Password)).Should().Be(0);
        var request = client.RequestAsync(TargetHost, rig.Target.Port);
        await Awaited.For(resolving.Task, "the proxy to start resolving the name");
        await rig.Time.WaitForTimerAsync(EgressProxyRig.ConnectTimeout, 2);

        rig.Time.Advance(EgressProxyRig.ConnectTimeout);

        (await Awaited.For(request, "the reply to the request")).Should().Be(Socks5Reply.HostUnreachable);
        rig.Blocked.Signals.Should().BeEmpty();
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task A_resolver_that_ignores_cancellation_cannot_hold_the_dial_past_the_connect_timeout()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var resolving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Resolve = async (_, _) =>
        {
            resolving.TrySetResult();
            await release.Task;
            resolved.TrySetResult();
            return [IPAddress.Loopback];
        };
        var instance = rig.Open(TargetHost);

        try
        {
            await using var client = await rig.RawClientAsync();
            (await client.AuthenticateAsync(instance.Credentials.Username, instance.Credentials.Password)).Should().Be(0);
            var request = client.RequestAsync(TargetHost, rig.Target.Port);
            await Awaited.For(resolving.Task, "the proxy to start resolving the name");
            await rig.Time.WaitForTimerAsync(EgressProxyRig.ConnectTimeout, 2);

            rig.Time.Advance(EgressProxyRig.ConnectTimeout);

            (await Awaited.For(request, "the reply to the request")).Should().Be(Socks5Reply.HostUnreachable);
            await rig.AssertIdleAsync();
            release.SetResult();
            await Awaited.For(resolved.Task, "the resolver to finish");
            await rig.Target.ProbeAsync();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task A_socket_that_arrives_after_the_dial_was_abandoned_is_disposed_and_a_failed_connect_is_observed()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var arriving = new TaskCompletionSource<Socket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failing = new TaskCompletionSource<Socket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposing = PoolEgressSession.DisposeWhenLate(arriving.Task);
        var observing = PoolEgressSession.DisposeWhenLate(failing.Task);
        var late = new Socket(SocketType.Stream, ProtocolType.Tcp);

        try
        {
            failing.SetException(new SocketException((int)SocketError.ConnectionRefused));
            arriving.SetResult(late);

            await Awaited.For(disposing, "the late socket to be disposed");
            await Awaited.For(observing, "the failed connect to be observed");
            late.SafeHandle.IsClosed.Should().BeTrue();
            failing.Task.Exception.Should().NotBeNull();
        }
        finally
        {
            late.Dispose();
        }
    }

    [Fact]
    public async Task The_handshake_deadline_does_not_end_a_dial_that_is_still_running()
    {
        var connectTimeout = TimeSpan.FromMinutes(5);
        await using var rig = await EgressProxyRig.StartAsync(connectTimeout: connectTimeout);
        var resolving = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Resolve = async (_, token) =>
        {
            resolving.TrySetResult(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return [];
        };
        var instance = rig.Open(TargetHost);
        await using var client = await rig.RawClientAsync();
        (await client.AuthenticateAsync(instance.Credentials.Username, instance.Credentials.Password)).Should().Be(0);
        var request = client.RequestAsync(TargetHost, rig.Target.Port);
        var token = await Awaited.For(resolving.Task, "the proxy to start resolving the name");
        await rig.Time.WaitForTimerAsync(connectTimeout);

        rig.Time.Advance(PoolEgressLimits.HandshakeTimeout);

        token.IsCancellationRequested.Should().BeFalse();
        rig.Time.Advance(connectTimeout);
        (await Awaited.For(request, "the reply to the request")).Should().Be(Socks5Reply.HostUnreachable);
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task A_connection_past_the_instance_limit_is_refused_and_other_instances_still_connect()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var crowded = rig.Open(TargetHost);
        var other = rig.Open(TargetHost);
        var held = rig.Grants.Authenticate(PoolEgressListener.Loopback,
            Encoding.UTF8.GetBytes(crowded.Credentials.Username), Encoding.UTF8.GetBytes(crowded.Credentials.Password))!;
        for (var taken = 0; taken < PoolEgressLimits.MaxConnectionsPerInstance - 1; taken++)
        {
            held.TryEnter().Should().BeTrue();
        }

        await using var last = await rig.ConnectAsync(crowded, TargetHost, rig.Target.Port);
        await using var refused = await rig.ConnectAsync(crowded, TargetHost, rig.Target.Port);
        await using var elsewhere = await rig.ConnectAsync(other, TargetHost, rig.Target.Port);

        last.Reply.Should().Be(Socks5Reply.Succeeded);
        refused.Reply.Should().Be(Socks5Reply.GeneralFailure);
        (await refused.ReadToEndAsync("the end of the refused connection")).Should().BeEmpty();
        elsewhere.Reply.Should().Be(Socks5Reply.Succeeded);
        var warning = rig.Logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Subject;
        warning.Message.Should().Contain(crowded.InstanceId.ToString("N")).And.Contain("256");

        last.ShutdownSend();
        (await last.ReadToEndAsync("the end of the relay")).Should().BeEmpty();
        elsewhere.ShutdownSend();
        (await elsewhere.ReadToEndAsync("the end of the other relay")).Should().BeEmpty();
        await rig.AssertIdleAsync();
        await using var again = await rig.ConnectAsync(crowded, TargetHost, rig.Target.Port);
        again.Reply.Should().Be(Socks5Reply.Succeeded);
    }

    [Fact]
    public async Task A_second_instance_connects_while_other_instances_have_many_dials_in_progress()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var held = new HeldDials(rig);
        var dialing = new List<SocksClient>();
        try
        {
            var holders = Enumerable.Range(0, (PoolEgressLimits.MaxPendingHandshakes / PoolEgressLimits.MaxDialsPerInstance) + 1)
                .Select(_ => rig.Open(HeldDials.Host))
                .ToList();
            foreach (var holder in holders)
            {
                for (var dial = 0; dial < PoolEgressLimits.MaxDialsPerInstance; dial++)
                {
                    dialing.Add(await held.StartAsync(holder));
                }
            }

            await held.WaitForDialsAsync(holders.Count * PoolEgressLimits.MaxDialsPerInstance);
            var other = rig.Open(TargetHost);

            await using var connected = await rig.ConnectAsync(other, TargetHost, rig.Target.Port);

            connected.Reply.Should().Be(Socks5Reply.Succeeded);
        }
        finally
        {
            foreach (var client in dialing)
            {
                await client.DisposeAsync();
            }

            foreach (var client in dialing)
            {
                await client.ObserveRequestAsync();
            }
        }
    }

    [Fact]
    public async Task A_dial_beyond_the_per_instance_limit_is_refused_and_the_place_returns_when_a_dial_ends()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var held = new HeldDials(rig);
        var instance = rig.Open(HeldDials.Host);
        var dialing = new List<SocksClient>();
        try
        {
            for (var dial = 0; dial < PoolEgressLimits.MaxDialsPerInstance; dial++)
            {
                dialing.Add(await held.StartAsync(instance));
            }

            await held.WaitForDialsAsync(PoolEgressLimits.MaxDialsPerInstance);
            await using var refused = await rig.RawClientAsync();
            (await refused.AuthenticateAsync(instance.Credentials.Username, instance.Credentials.Password)).Should().Be(0);

            (await refused.RequestAsync(HeldDials.Host, rig.Target.Port)).Should().Be(Socks5Reply.GeneralFailure);
            (await refused.ReadToEndAsync("the end of the refused connection")).Should().BeEmpty();
            rig.ResolveCalls.Should().Be(PoolEgressLimits.MaxDialsPerInstance);

            held.EndOneDial();
            var ended = await Awaited.For(Task.WhenAny(dialing.Select(client => client.ReplyTask())), "a dial to end");
            (await ended.WaitAsync(HangGuard)).Should().Be(Socks5Reply.HostUnreachable);
            dialing.Add(await held.StartAsync(instance));
            await held.WaitForDialsAsync(PoolEgressLimits.MaxDialsPerInstance + 1);
        }
        finally
        {
            foreach (var client in dialing)
            {
                await client.DisposeAsync();
            }

            foreach (var client in dialing)
            {
                await client.ObserveRequestAsync();
            }
        }
    }

    [Fact]
    public async Task A_refused_dial_is_logged_once_per_saturation()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var held = new HeldDials(rig);
        var instance = rig.Open(HeldDials.Host);
        var dialing = new List<SocksClient>();
        try
        {
            for (var dial = 0; dial < PoolEgressLimits.MaxDialsPerInstance; dial++)
            {
                dialing.Add(await held.StartAsync(instance));
            }

            await held.WaitForDialsAsync(PoolEgressLimits.MaxDialsPerInstance);
            for (var refusal = 0; refusal < 3; refusal++)
            {
                await RefusedDialAsync(rig, instance);
            }

            DialLimitWarnings(rig, instance).Should().ContainSingle();

            held.EndOneDial();
            (await Awaited.For(await Awaited.For(Task.WhenAny(dialing.Select(client => client.ReplyTask())), "a dial to end"), "its reply"))
                .Should().Be(Socks5Reply.HostUnreachable);
            dialing.Add(await held.StartAsync(instance));
            await held.WaitForDialsAsync(PoolEgressLimits.MaxDialsPerInstance + 1);
            await RefusedDialAsync(rig, instance);
            await RefusedDialAsync(rig, instance);

            DialLimitWarnings(rig, instance).Should().HaveCount(2);
        }
        finally
        {
            foreach (var client in dialing)
            {
                await client.DisposeAsync();
            }

            foreach (var client in dialing)
            {
                await client.ObserveRequestAsync();
            }
        }
    }

    private static async Task RefusedDialAsync(EgressProxyRig rig, RigInstance instance)
    {
        await using var refused = await rig.RawClientAsync();
        (await refused.AuthenticateAsync(instance.Credentials.Username, instance.Credentials.Password)).Should().Be(0);
        (await refused.RequestAsync(HeldDials.Host, rig.Target.Port)).Should().Be(Socks5Reply.GeneralFailure);
    }

    private static IReadOnlyList<(LogLevel Level, string Message)> DialLimitWarnings(EgressProxyRig rig, RigInstance instance) =>
        [.. rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains(instance.InstanceId.ToString("N"))
            && entry.Message.Contains("dials"))];

    [Fact]
    public async Task The_saturation_warning_names_the_instance_whose_authenticated_connections_hold_the_places()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var instance = rig.Open(TargetHost);
        var silent = new List<SocksClient>();
        try
        {
            for (var index = 0; index < PoolEgressLimits.MaxPendingHandshakes; index++)
            {
                var client = await rig.RawClientAsync();
                silent.Add(client);
                (await client.AuthenticateAsync(instance.Credentials.Username, instance.Credentials.Password)).Should().Be(0);
            }

            await rig.Time.WaitForTimerAsync(PoolEgressLimits.HandshakeTimeout, PoolEgressLimits.MaxPendingHandshakes);
            await using var over = await rig.RawClientAsync();

            (await over.ReadToEndAsync("the end of the connection past the limit")).Should().BeEmpty();
            var warning = rig.Logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Subject;
            warning.Message.Should().Contain(instance.InstanceId.ToString("N"));
        }
        finally
        {
            foreach (var client in silent)
            {
                await client.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Silent_connections_still_fill_the_pending_budget_until_the_handshake_timeout()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var silent = new List<SocksClient>();
        try
        {
            for (var index = 0; index < PoolEgressLimits.MaxPendingHandshakes; index++)
            {
                silent.Add(await rig.RawClientAsync());
            }

            await rig.Time.WaitForTimerAsync(PoolEgressLimits.HandshakeTimeout, PoolEgressLimits.MaxPendingHandshakes);
            await using var over = await rig.RawClientAsync();

            (await over.ReadToEndAsync("the end of the connection past the limit")).Should().BeEmpty();
            rig.Proxy.OpenConnections.Should().Be(PoolEgressLimits.MaxPendingHandshakes);

            rig.Time.Advance(PoolEgressLimits.HandshakeTimeout);
            foreach (var client in silent)
            {
                (await client.ReadToEndAsync("the end of a silent connection")).Should().BeEmpty();
            }

            await rig.AssertIdleAsync();
            await using var afterwards = await rig.RawClientAsync();
            await afterwards.SendAsync([5, 1, 2]);
            (await afterwards.ReadExactlyAsync(2, "the method selection")).Should().Equal(5, 2);
        }
        finally
        {
            foreach (var client in silent)
            {
                await client.DisposeAsync();
            }
        }
    }

    [Theory]
    [InlineData(new byte[] { 4, 1, 0, 80, 127, 0, 0, 1, 0 })]
    [InlineData(new byte[] { 0x16, 3, 1, 0, 0xFF, 1, 0, 0, 0xFB })]
    [InlineData(new byte[] { 5, 0 })]
    public async Task Garbage_in_place_of_a_greeting_closes_the_connection(byte[] garbage)
    {
        await using var rig = await EgressProxyRig.StartAsync();
        await using var client = await rig.RawClientAsync();

        await client.SendAsync(garbage);
        client.ShutdownSend();

        (await client.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task An_unexpected_failure_closes_only_its_connection_and_is_logged_once()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        rig.Resolve = (_, _) => throw new InvalidOperationException("resolver failure");
        var instance = rig.Open(TargetHost);
        await using var failing = await rig.RawClientAsync();
        (await failing.AuthenticateAsync(instance.Credentials.Username, instance.Credentials.Password)).Should().Be(0);

        await failing.SendAsync([5, 1, 0, 3, (byte)TargetHost.Length, .. Encoding.ASCII.GetBytes(TargetHost), 0x01, 0xBB]);

        (await failing.ReadToEndAsync("the end of the failed connection")).Should().BeEmpty();
        await rig.AssertIdleAsync();
        var entry = rig.Logs.Entries.Should().ContainSingle(logged => logged.Level == LogLevel.Error).Subject;
        (entry.Message.Contains(instance.Credentials.Password) || entry.Message.Contains(instance.Credentials.Username)).Should().BeFalse("the error carries no credentials");
        rig.Resolve = (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Loopback]);
        await using var healthy = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port);
        healthy.Reply.Should().Be(Socks5Reply.Succeeded);
    }

    [Fact]
    public async Task Stopping_the_proxy_closes_open_relays()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var instance = rig.Open(TargetHost);
        await using var client = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port);
        client.Reply.Should().Be(Socks5Reply.Succeeded);

        await Awaited.For(rig.Proxy.StopAsync(TestContext.Current.CancellationToken), "the proxy to stop");

        (await client.ReadToEndAsync("the end of the relay")).Should().BeEmpty();
        rig.Proxy.OpenConnections.Should().Be(0);
        var late = () => rig.RawClientAsync();
        await late.Should().ThrowAsync<SocketException>();
    }

    [Fact]
    public async Task The_end_point_is_unavailable_before_the_start_and_disposing_is_safe_at_any_time()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var proxy = new PoolEgressProxy(
            rig.Grants, rig.Guard, Options.Create(new SsrfGuardOptions()), Options.Create(new PluginPoolsOptions()),
            new SafeModeState(false, null), rig.Time, NullLogger<PoolEgressProxy>.Instance);

        var endPoint = () => proxy.EndPoint;

        endPoint.Should().Throw<InvalidOperationException>();
        await proxy.DisposeAsync();
        await proxy.DisposeAsync();
    }

    [Fact]
    public async Task Without_the_section_only_the_loopback_listener_exists()
    {
        await using var rig = await EgressProxyRig.StartAsync();

        rig.Proxy.AdvertisedEndPoint.Should().BeNull();
        rig.Proxy.EndPoint.Address.Should().Be(IPAddress.Loopback);
        rig.Logs.Entries.Should().NotContain(entry => entry.Level == LogLevel.Information);
    }

    [Fact]
    public async Task With_the_section_a_second_listener_is_bound_to_the_configured_address_and_advertised_by_the_configured_host()
    {
        await using var rig = await EgressProxyRig.StartAsync(network: true);

        var advertised = rig.Proxy.AdvertisedEndPoint!.Value;

        advertised.Host.Should().Be(EgressProxyRig.AdvertisedHost);
        advertised.Port.Should().BeGreaterThan(0).And.NotBe(rig.Proxy.EndPoint.Port);
        await using var client = await rig.RawNetworkClientAsync();
        await client.SendAsync([5, 1, 2]);
        (await client.ReadExactlyAsync(2, "the method selection")).Should().Equal(5, 2);
    }

    [Fact]
    public async Task A_network_grant_is_served_on_the_network_listener_and_refused_on_loopback()
    {
        await using var rig = await EgressProxyRig.StartAsync(network: true);
        var instance = rig.OpenOn(PoolEgressListener.Network, TargetHost);

        await using var served = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port, onNetwork: true);
        await using var refused = await rig.RawClientAsync();

        served.Reply.Should().Be(Socks5Reply.Succeeded);
        (await refused.AuthenticateAsync(instance.Credentials.Username, instance.Credentials.Password)).Should().Be(1);
    }

    [Fact]
    public async Task A_default_pool_grant_is_served_on_loopback_and_refused_on_the_network_listener()
    {
        await using var rig = await EgressProxyRig.StartAsync(network: true);
        var instance = rig.Open(TargetHost);

        await using var served = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port);
        await using var refused = await rig.RawNetworkClientAsync();

        served.Reply.Should().Be(Socks5Reply.Succeeded);
        (await refused.AuthenticateAsync(instance.Credentials.Username, instance.Credentials.Password)).Should().Be(1);
    }

    [Fact]
    public async Task A_refusal_on_the_wrong_listener_reads_as_wrong_credentials()
    {
        await using var rig = await EgressProxyRig.StartAsync(network: true);
        var network = rig.OpenOn(PoolEgressListener.Network, TargetHost);
        await using var wrongListener = await rig.RawClientAsync();
        await using var wrongPassword = await rig.RawNetworkClientAsync();

        var onWrongListener = await wrongListener.AuthenticateAsync(network.Credentials.Username, network.Credentials.Password);
        var withWrongPassword = await wrongPassword.AuthenticateAsync(network.Credentials.Username, network.Credentials.Password + "x");

        onWrongListener.Should().Be(withWrongPassword).And.Be(1);
        (await wrongListener.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        (await wrongPassword.ReadToEndAsync("the end of the connection")).Should().BeEmpty();
        rig.Logs.Entries.Any(entry => entry.Level == LogLevel.Warning).Should().BeTrue("both refusals are logged");
        rig.Logs.Entries.Any(entry => entry.Message.Contains(network.Credentials.Username) || entry.Message.Contains(network.Credentials.Password))
            .Should().BeFalse("no log line holds the proxy user name or password");
    }

    [Fact]
    public async Task The_places_of_the_network_listener_and_of_the_loopback_listener_are_separate()
    {
        await using var rig = await EgressProxyRig.StartAsync(network: true);
        var silent = new List<SocksClient>();
        try
        {
            for (var index = 0; index < PoolEgressLimits.PendingPerSource; index++)
            {
                silent.Add(await rig.RawNetworkClientAsync());
            }

            await rig.Time.WaitForTimerAsync(PoolEgressLimits.HandshakeTimeout, PoolEgressLimits.PendingPerSource);
            await using var over = await rig.RawNetworkClientAsync();
            (await over.ReadToEndAsync("the end of the network connection past the limit")).Should().BeEmpty();

            var loopbackPlaces = PoolEgressLimits.MaxPendingHandshakes - 1;
            for (var index = 0; index < loopbackPlaces; index++)
            {
                silent.Add(await rig.RawClientAsync());
            }

            await rig.Time.WaitForTimerAsync(PoolEgressLimits.HandshakeTimeout, PoolEgressLimits.PendingPerSource + loopbackPlaces);
            await using var lastOnLoopback = await rig.RawClientAsync();
            await lastOnLoopback.SendAsync([5, 1, 2]);

            (await lastOnLoopback.ReadExactlyAsync(2, "the method selection on loopback")).Should().Equal(5, 2);
        }
        finally
        {
            foreach (var client in silent)
            {
                await client.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task A_network_bind_that_fails_stops_the_start_naming_the_keys_and_leaves_no_listener_bound()
    {
        using var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        var heldPort = ((IPEndPoint)holder.LocalEndpoint).Port;
        await using var proxy = NewProxy(new PoolEgressProxyOptions
        {
            ListenAddress = "127.0.0.1",
            Port = heldPort,
            AdvertisedHost = EgressProxyRig.AdvertisedHost,
        });

        var start = () => proxy.StartAsync(TestContext.Current.CancellationToken);

        var failure = (await start.Should().ThrowAsync<InvalidOperationException>()).Which;
        failure.Message.Should().Contain("Plugins:Pools:EgressProxy:ListenAddress")
            .And.Contain("Plugins:Pools:EgressProxy:Port")
            .And.Contain($"127.0.0.1:{heldPort}")
            .And.Contain(SocketError.AddressAlreadyInUse.ToString());
        failure.InnerException.Should().BeOfType<SocketException>();
        proxy.LoopbackStopped.Should().BeTrue();
    }

    [Fact]
    public async Task A_network_bind_that_fails_on_an_ipv6_address_names_it_in_brackets()
    {
        using var holder = new TcpListener(IPAddress.IPv6Loopback, 0);
        holder.Start();
        var heldPort = ((IPEndPoint)holder.LocalEndpoint).Port;
        await using var proxy = NewProxy(new PoolEgressProxyOptions
        {
            ListenAddress = "::1",
            Port = heldPort,
            AdvertisedHost = EgressProxyRig.AdvertisedHost,
        });

        var start = () => proxy.StartAsync(TestContext.Current.CancellationToken);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain($"[::1]:{heldPort} for pools");
    }

    [Fact]
    public async Task In_safe_mode_only_the_loopback_listener_is_started()
    {
        using var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        await using var proxy = NewProxy(
            new PoolEgressProxyOptions
            {
                ListenAddress = "127.0.0.1",
                Port = ((IPEndPoint)holder.LocalEndpoint).Port,
                AdvertisedHost = EgressProxyRig.AdvertisedHost,
            },
            safeMode: true);

        await proxy.StartAsync(TestContext.Current.CancellationToken);

        proxy.LoopbackStopped.Should().BeFalse();
        proxy.AdvertisedEndPoint.Should().BeNull();
        await using var client = await SocksClient.ConnectAsync(proxy.EndPoint);
        await client.SendAsync([5, 1, 2]);
        (await client.ReadExactlyAsync(2, "the method selection")).Should().Equal(5, 2);
    }

    [Fact]
    public async Task A_line_of_a_listener_names_that_listener()
    {
        await using var rig = await EgressProxyRig.StartAsync(network: true);
        await using var onLoopback = await rig.RawClientAsync();
        await using var onNetwork = await rig.RawNetworkClientAsync();

        (await onLoopback.AuthenticateAsync("nobody", "nothing")).Should().Be(1);
        (await onNetwork.AuthenticateAsync("nobody", "nothing")).Should().Be(1);
        await onLoopback.ReadToEndAsync("the end of the loopback connection");
        await onNetwork.ReadToEndAsync("the end of the network connection");

        var warnings = rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message).ToList();
        warnings.Should().HaveCount(2);
        warnings.Should().ContainSingle(message => message.Contains($"on {rig.Proxy.EndPoint};"));
        warnings.Should().ContainSingle(message => message.Contains($"on {rig.NetworkEndPoint};"));
    }

    [Fact]
    public async Task The_start_logs_the_listening_address_and_the_advertised_host_once()
    {
        await using var rig = await EgressProxyRig.StartAsync(network: true);

        var lines = rig.Logs.Entries.Where(entry => entry.Level == LogLevel.Information).Select(entry => entry.Message);

        lines.Should().Equal(
            $"The egress proxy listens on {rig.NetworkEndPoint} for pools that connect from outside; "
            + $"they are told to dial {EgressProxyRig.AdvertisedHost}:{rig.NetworkEndPoint.Port}.");
    }

    [Theory]
    [InlineData("2001:db8::1")]
    [InlineData("[2001:db8::1]")]
    public async Task An_ipv6_advertised_host_is_told_in_brackets_once(string advertisedHost)
    {
        var logs = new RecordingLoggerProvider();
        using var loggers = LoggerFactory.Create(builder => builder.AddProvider(logs));
        await using var proxy = NewProxy(
            new PoolEgressProxyOptions { ListenAddress = "::1", Port = 0, AdvertisedHost = advertisedHost },
            logger: loggers.CreateLogger<PoolEgressProxy>());

        await proxy.StartAsync(TestContext.Current.CancellationToken);

        var port = proxy.AdvertisedEndPoint!.Value.Port;
        logs.Entries.Where(entry => entry.Level == LogLevel.Information).Select(entry => entry.Message).Should().Equal(
            $"The egress proxy listens on [::1]:{port} for pools that connect from outside; "
            + $"they are told to dial [2001:db8::1]:{port}.");
    }

    [Theory]
    [InlineData("2001:db8::1")]
    [InlineData("[2001:db8::1]")]
    public async Task An_ipv6_advertised_host_is_handed_to_pools_without_brackets(string advertisedHost)
    {
        await using var proxy = NewProxy(new PoolEgressProxyOptions { ListenAddress = "127.0.0.1", Port = 0, AdvertisedHost = advertisedHost });

        await proxy.StartAsync(TestContext.Current.CancellationToken);

        proxy.AdvertisedEndPoint!.Value.Host.Should().Be("2001:db8::1");
    }

    private static PoolEgressProxy NewProxy(PoolEgressProxyOptions section, bool safeMode = false, ILogger<PoolEgressProxy>? logger = null)
    {
        var options = Options.Create(new SsrfGuardOptions());
        var guard = new SsrfGuard(options, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None);
        return new PoolEgressProxy(
            new PoolEgressGrants(NullLogger<PoolEgressGrants>.Instance), guard, options,
            Options.Create(new PluginPoolsOptions { EgressProxy = section }),
            new SafeModeState(safeMode, safeMode ? "test" : null), TimeProvider.System, logger ?? NullLogger<PoolEgressProxy>.Instance);
    }

    [Fact]
    public async Task A_stop_ends_the_connections_of_both_listeners()
    {
        await using var rig = await EgressProxyRig.StartAsync(network: true);
        var local = rig.Open(TargetHost);
        var remote = rig.OpenOn(PoolEgressListener.Network, TargetHost);
        await using var onLoopback = await rig.ConnectAsync(local, TargetHost, rig.Target.Port);
        await using var onNetwork = await rig.ConnectAsync(remote, TargetHost, rig.Target.Port, onNetwork: true);
        rig.Proxy.OpenConnections.Should().Be(2);

        await Awaited.For(rig.Proxy.StopAsync(TestContext.Current.CancellationToken), "the proxy to stop");

        (await onLoopback.ReadToEndAsync("the end of the loopback relay")).Should().BeEmpty();
        (await onNetwork.ReadToEndAsync("the end of the network relay")).Should().BeEmpty();
        rig.Proxy.OpenConnections.Should().Be(0);
    }

    private static PoolEgressGrant GrantOf(EgressProxyRig rig, RigInstance instance) =>
        rig.Grants.Authenticate(PoolEgressListener.Loopback,
            Encoding.UTF8.GetBytes(instance.Credentials.Username), Encoding.UTF8.GetBytes(instance.Credentials.Password))!;

    private static PoolEgressSession SessionOf(EgressProxyRig rig, PoolEgressGrant grant) =>
        new(grant, rig.Guard, EgressProxyRig.ConnectTimeout, rig.Time, rig.Logs.CreateLogger("session"));

    [Fact]
    public async Task A_closed_grant_is_reported_closed_and_not_full()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var instance = rig.Open(TargetHost);
        var session = SessionOf(rig, GrantOf(rig, instance));
        rig.Grants.Close(instance.Binding);

        session.TryEnter().Should().Be(Socks5Entry.Closed);

        rig.Logs.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task The_limit_is_reported_once_until_an_exit_brings_the_instance_below_it()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var instance = rig.Open(TargetHost);
        var grant = GrantOf(rig, instance);
        var session = SessionOf(rig, grant);
        for (var taken = 0; taken < PoolEgressLimits.MaxConnectionsPerInstance; taken++)
        {
            session.TryEnter().Should().Be(Socks5Entry.Entered);
        }

        session.TryEnter().Should().Be(Socks5Entry.Full);
        session.TryEnter().Should().Be(Socks5Entry.Full);

        rig.Logs.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning);
        session.Exit();
        session.TryEnter().Should().Be(Socks5Entry.Entered);
        session.TryEnter().Should().Be(Socks5Entry.Full);
        rig.Logs.Entries.Count(entry => entry.Level == LogLevel.Warning).Should().Be(2);
    }

    [Fact]
    public async Task A_dial_to_a_host_outside_the_grant_is_refused_by_the_session_itself_without_a_record()
    {
        await using var rig = await EgressProxyRig.StartAsync();
        var instance = rig.Open("*.example.test");
        var session = SessionOf(rig, GrantOf(rig, instance));

        var dial = await Awaited.For(
            session.DialAsync("elsewhere.invalid", rig.Target.Port, TestContext.Current.CancellationToken), "the dial to answer");

        dial.Socket.Should().BeNull();
        dial.Reply.Should().Be(Socks5Reply.NotAllowed);
        rig.Blocked.Signals.Should().BeEmpty();
        rig.ResolveCalls.Should().Be(0);
        await rig.Target.ProbeAsync();
    }
}

internal sealed class HeldDials
{
    public const string Host = "hold.example.test";

    private readonly EgressProxyRig rig;
    private readonly SemaphoreSlim ending = new(0);
    private readonly object gate = new();
    private readonly List<(int Count, TaskCompletionSource Reached)> waiting = [];
    private int dials;

    public HeldDials(EgressProxyRig rig)
    {
        this.rig = rig;
        rig.Resolve = ResolveAsync;
    }

    public async Task<SocksClient> StartAsync(RigInstance instance)
    {
        var client = await rig.RawClientAsync();
        (await client.AuthenticateAsync(instance.Credentials.Username, instance.Credentials.Password)).Should().Be(0);
        client.BeginRequest(Host, rig.Target.Port);
        return client;
    }

    public Task WaitForDialsAsync(int count)
    {
        TaskCompletionSource reached;
        lock (gate)
        {
            reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (dials >= count)
            {
                reached.SetResult();
            }
            else
            {
                waiting.Add((count, reached));
            }
        }

        return Awaited.For(reached.Task, $"{count} dials to be in progress");
    }

    public void EndOneDial() => ending.Release();

    private async Task<IPAddress[]> ResolveAsync(string host, CancellationToken token)
    {
        if (host != Host)
        {
            return [IPAddress.Loopback];
        }

        lock (gate)
        {
            dials++;
            foreach (var entry in waiting.Where(entry => dials >= entry.Count).ToList())
            {
                entry.Reached.TrySetResult();
                waiting.Remove(entry);
            }
        }

        await ending.WaitAsync(token);
        return [];
    }
}
