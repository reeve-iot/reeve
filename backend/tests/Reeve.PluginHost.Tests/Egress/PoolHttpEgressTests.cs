using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Egress;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;
using static Reeve.PluginHost.Tests.Egress.LoopbackHttpServer;

namespace Reeve.PluginHost.Tests.Egress;

public sealed partial class PoolHttpEgressTests
{
    [Fact]
    public async Task A_request_goes_through_the_proxy_with_the_instances_credentials_and_the_name_unresolved()
    {
        await using var http = new LoopbackHttpServer(_ => ServedResponse.Ok("hello"));
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(http.EndPoint));
        using var client = rig.Egress.CreateHttpClient();

        var body = await Guarded.For(client.GetStringAsync($"http://granted.invalid:{http.Port}/status", TestContext.Current.CancellationToken), "the response");

        body.Should().Be("hello");
        var connection = (await rig.Socks.WaitForConnectionsAsync(1)).Should().ContainSingle().Subject;
        connection.OfferedMethods.Should().Contain((byte)2);
        connection.Username.Should().Be(EgressRig.Username);
        (connection.Password == EgressRig.Password).Should().BeTrue("the proxy is given the instance password");
        connection.Command.Should().Be(1, "the proxy is asked to CONNECT");
        connection.AddressType.Should().Be(3, "the name goes to the proxy as a name");
        connection.Host.Should().Be("granted.invalid");
        connection.TargetPort.Should().Be(http.Port);
        http.Requests.Should().ContainSingle().Which.Headers["Host"].Should().Be($"granted.invalid:{http.Port}");
        rig.Backend.Requests<EgressAdmitRequest>(EgressTargets.Admit).Should().ContainSingle()
            .Which.Should().Be(new EgressAdmitRequest(rig.InstanceId, "granted.invalid", http.Port));
    }

    [Theory]
    [InlineData("127.0.0.1", 1)]
    [InlineData("[::1]", 4)]
    [InlineData("localhost", 3)]
    public async Task A_loopback_target_still_goes_through_the_proxy(string authority, byte addressType)
    {
        if (addressType == 4 && !CanBindIpv6Loopback())
        {
            Assert.Skip("The IPv6 loopback cannot be bound on this machine.");
        }

        await using var http = new LoopbackHttpServer(_ => ServedResponse.Ok("hello"));
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(http.EndPoint));
        using var client = rig.Egress.CreateHttpClient();

        var body = await Guarded.For(client.GetStringAsync($"http://{authority}:{http.Port}/", TestContext.Current.CancellationToken), "the response");

        var expectedHost = authority.Trim('[', ']');
        body.Should().Be("hello");
        var connection = rig.Socks.Connections.Should().ContainSingle().Subject;
        connection.AddressType.Should().Be(addressType);
        connection.Host.Should().Be(expectedHost);
        connection.TargetPort.Should().Be(http.Port);
        http.Requests.Should().ContainSingle("the only connection the server saw is the one the proxy relayed");
        rig.Backend.Requests<EgressAdmitRequest>(EgressTargets.Admit).Should().ContainSingle()
            .Which.Should().Be(new EgressAdmitRequest(rig.InstanceId, expectedHost, http.Port));
    }

    [Fact]
    public async Task A_redirect_to_another_host_opens_a_second_proxy_connection_with_that_name()
    {
        LoopbackHttpServer? http = null;
        http = new LoopbackHttpServer(request => request.Target == "/start"
            ? ServedResponse.Redirect($"http://second.test:{http!.Port}/final")
            : ServedResponse.Ok("final"));
        await using var server = http;
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(http.EndPoint));
        using var client = rig.Egress.CreateHttpClient();

        var body = await Guarded.For(client.GetStringAsync($"http://granted.test:{http.Port}/start", TestContext.Current.CancellationToken), "the final response");

        body.Should().Be("final");
        var connections = await rig.Socks.WaitForConnectionsAsync(2);
        connections.Select(connection => connection.Host).Should().Equal("granted.test", "second.test");
        connections.All(connection => connection.Username == EgressRig.Username && connection.Password == EgressRig.Password).Should().BeTrue("every connection authenticates with the instance credentials");
        rig.Backend.Requests<EgressAdmitRequest>(EgressTargets.Admit).Select(request => request.Host).Should().Equal("granted.test", "second.test");
    }

    [Fact]
    public async Task A_redirect_to_a_host_outside_the_grant_throws_before_any_dial()
    {
        LoopbackHttpServer? http = null;
        http = new LoopbackHttpServer(_ => ServedResponse.Redirect($"http://outside.test:{http!.Port}/"));
        await using var server = http;
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(http.EndPoint));
        rig.Backend.Admit = request => request.Host != "outside.test";
        using var client = rig.Egress.CreateHttpClient();

        var refusal = await Assert.ThrowsAsync<PluginEgressNotAllowedException>(
            () => Guarded.For(client.GetAsync($"http://granted.test:{http.Port}/", TestContext.Current.CancellationToken), "the refusal"));

        refusal.Host.Should().Be("outside.test");
        rig.Socks.Connections.Should().ContainSingle().Which.Host.Should().Be("granted.test");
        rig.Backend.Requests<EgressAdmitRequest>(EgressTargets.Admit).Select(request => request.Host).Should().Equal("granted.test", "outside.test");
    }

    [Theory]
    [InlineData(RecordingSocksServer.NotAllowed)]
    [InlineData(RecordingSocksServer.GeneralFailure)]
    [InlineData(RecordingSocksServer.HostUnreachable)]
    public async Task A_refusal_by_the_proxy_is_an_http_request_exception(byte code)
    {
        await using var rig = new EgressRig(_ => SocksAnswer.Refuse(code));
        using var client = rig.Egress.CreateHttpClient();

        var failure = await Assert.ThrowsAsync<HttpRequestException>(
            () => Guarded.For(client.GetAsync("http://granted.test:8080/", TestContext.Current.CancellationToken), "the failure"));

        failure.ToString().Contains(EgressRig.Password).Should().BeFalse("the failure does not carry the password");
        rig.Socks.Connections.Should().ContainSingle();
    }

    [Fact]
    public async Task A_proxy_that_holds_its_reply_past_the_connect_timeout_fails_the_request_with_a_http_request_exception()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = new EgressRig(_ => SocksAnswer.Held(release.Task, new IPEndPoint(IPAddress.Loopback, 1)), connectTimeoutMs: 2000);
        using var client = rig.Egress.CreateHttpClient();
        try
        {
            var failure = await Assert.ThrowsAsync<HttpRequestException>(
                () => Guarded.For(client.GetAsync("http://granted.test:8080/", TestContext.Current.CancellationToken), "the failure"));

            failure.ToString().Contains(EgressRig.Password).Should().BeFalse("the failure does not carry the password");
            (await rig.Socks.WaitForConnectionsAsync(1)).Should().ContainSingle();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task A_buffered_body_over_the_limit_is_refused()
    {
        await using var http = new LoopbackHttpServer(request => ServedResponse.Ok(request.Target == "/big" ? new string('x', 64) : "ok"));
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(http.EndPoint), maxResponseContentBufferBytes: 16);
        using var client = rig.Egress.CreateHttpClient();

        var small = await Guarded.For(client.GetStringAsync($"http://granted.test:{http.Port}/small", TestContext.Current.CancellationToken), "the small body");
        var failure = await Assert.ThrowsAsync<HttpRequestException>(
            () => Guarded.For(client.GetStringAsync($"http://granted.test:{http.Port}/big", TestContext.Current.CancellationToken), "the refusal"));

        small.Should().Be("ok");
        failure.Message.Should().Contain("16");
    }

    [Fact]
    public async Task A_call_is_logged_with_its_redacted_path_and_marked_as_reported_by_the_plugin_process()
    {
        EgressRig? rig = null;
        await using var http = new LoopbackHttpServer(_ =>
        {
            rig!.Time.Advance(TimeSpan.FromMilliseconds(250));
            return ServedResponse.Ok();
        });
        rig = new EgressRig(_ => SocksAnswer.Relay(http.EndPoint));
        await using var owned = rig;
        using var client = rig.Egress.CreateHttpClient();
        using var named = new HttpRequestMessage(HttpMethod.Get, $"http://granted.test:{http.Port}/devices/abcdef0123456789abcdef");
        named.Options.Set(PluginHttpRequestOptions.PathTemplate, "/devices/{id}");

        using var first = await Guarded.For(client.SendAsync(named, TestContext.Current.CancellationToken), "the named call");
        using var second = await Guarded.For(client.GetAsync($"http://granted.test:{http.Port}/secret-segment", TestContext.Current.CancellationToken), "the unnamed call");

        var lines = rig.Logs.Entries.Where(entry => entry.Category == "plugin").ToList();
        lines.Should().HaveCount(2);
        lines.Should().OnlyContain(entry => entry.Level == LogLevel.Information);
        lines[0].Message.Should().Be("Plugin HTTP GET granted.test/devices/{id} -> 200 in 250ms (reported by the plugin process)");
        lines[1].Message.Should().MatchRegex(RedactedLine()).And.NotContain("secret-segment");
    }

    [Fact]
    public async Task A_failed_call_is_logged_as_a_warning_with_the_error_type()
    {
        await using var rig = new EgressRig(_ => SocksAnswer.Refuse(RecordingSocksServer.NotAllowed));
        using var client = rig.Egress.CreateHttpClient();

        await Assert.ThrowsAsync<HttpRequestException>(
            () => Guarded.For(client.GetAsync("http://granted.test:8080/secret-segment", TestContext.Current.CancellationToken), "the failure"));

        var line = rig.Logs.Entries.Where(entry => entry.Category == "plugin").Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning);
        line.Message.Should().MatchRegex(RedactedWarning("HttpRequestException")).And.NotContain("secret-segment");
        line.Exception.Should().BeNull("the exception's message may carry the address");
    }

    [Fact]
    public async Task A_host_the_backend_refuses_is_logged_as_a_warning_with_the_error_type()
    {
        await using var rig = new EgressRig(_ => SocksAnswer.Refuse(RecordingSocksServer.NotAllowed));
        rig.Backend.Admit = _ => false;
        using var client = rig.Egress.CreateHttpClient();

        await Assert.ThrowsAsync<PluginEgressNotAllowedException>(
            () => Guarded.For(client.GetAsync("http://granted.test:8080/secret-segment", TestContext.Current.CancellationToken), "the refusal"));

        var line = rig.Logs.Entries.Where(entry => entry.Category == "plugin").Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning);
        line.Message.Should().MatchRegex(RedactedWarning("PluginEgressNotAllowedException"));
        rig.Socks.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_while_nothing_listens_at_the_proxy_address_logs_the_proxy_and_fails_as_before()
    {
        using var held = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        held.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var proxy = (IPEndPoint)held.LocalEndPoint!;
        await using var rig = new EgressRig(_ => SocksAnswer.Refuse(RecordingSocksServer.NotAllowed), proxyAddress: proxy);
        using var client = rig.Egress.CreateHttpClient();

        var failure = await Assert.ThrowsAsync<HttpRequestException>(
            () => Guarded.For(client.GetAsync("http://granted.test:8080/secret-segment", TestContext.Current.CancellationToken), "the failure"));

        failure.HttpRequestError.Should().Be(HttpRequestError.ConnectionError);
        var line = rig.Logs.Entries.Where(entry => entry.Category == "plugin").Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning);
        line.Message.Should().Be(
            $"Plugin HTTP GET granted.test/<redacted:{RedactedSegment(line.Message)}> failed (the egress proxy 127.0.0.1:{proxy.Port} cannot be reached: HttpRequestException) after 0ms (reported by the plugin process)");
        line.Message.Contains(EgressRig.Password).Should().BeFalse("the line carries no credential");
        line.Message.Contains(EgressRig.Username).Should().BeFalse("the line carries no credential");
        line.Exception.Should().BeNull();
        rig.Socks.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_the_proxy_refuses_keeps_its_present_line()
    {
        await using var rig = new EgressRig(_ => SocksAnswer.Refuse(RecordingSocksServer.HostUnreachable));
        using var client = rig.Egress.CreateHttpClient();

        var failure = await Assert.ThrowsAsync<HttpRequestException>(
            () => Guarded.For(client.GetAsync("http://granted.test:8080/secret-segment", TestContext.Current.CancellationToken), "the failure"));

        failure.HttpRequestError.Should().Be(HttpRequestError.ProxyTunnelError);
        var line = rig.Logs.Entries.Where(entry => entry.Category == "plugin").Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning);
        line.Message.Should().MatchRegex(RedactedWarning("HttpRequestException"));
        line.Message.Should().NotContain("egress proxy");
    }

    [Fact]
    public async Task A_request_while_the_proxy_host_name_does_not_resolve_logs_the_proxy_and_fails_as_before()
    {
        await using var rig = new EgressRig(_ => SocksAnswer.Refuse(RecordingSocksServer.NotAllowed), proxyHost: "egress-proxy.invalid");
        using var client = rig.Egress.CreateHttpClient();

        var failure = await Assert.ThrowsAsync<HttpRequestException>(
            () => Guarded.For(client.GetAsync("http://granted.test:8080/secret-segment", TestContext.Current.CancellationToken), "the failure"));

        failure.HttpRequestError.Should().BeOneOf(HttpRequestError.NameResolutionError, HttpRequestError.ConnectionError);
        var line = rig.Logs.Entries.Where(entry => entry.Category == "plugin").Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning);
        line.Message.Should().Be(
            $"Plugin HTTP GET granted.test/<redacted:{RedactedSegment(line.Message)}> failed (the egress proxy egress-proxy.invalid:{rig.Settings.ProxyPort} cannot be reached: HttpRequestException) after 0ms (reported by the plugin process)");
        line.Message.Contains(EgressRig.Password).Should().BeFalse("the line carries no credential");
        line.Message.Contains(EgressRig.Username).Should().BeFalse("the line carries no credential");
        line.Exception.Should().BeNull();
        rig.Socks.Connections.Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_while_nothing_listens_at_an_ipv6_proxy_address_logs_the_proxy_in_brackets_once()
    {
        var logs = new RecordingLoggerFactory();
        using var invoker = LogInvoker(logs, new FakeTimeProvider(), "::1", false, new HttpRequestException(HttpRequestError.ConnectionError, "refused"));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => Guarded.For(invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://granted.test:8080/secret-segment"), TestContext.Current.CancellationToken), "the failure"));

        var line = logs.Entries.Where(entry => entry.Category == "plugin").Should().ContainSingle().Subject;
        line.Message.Should().Contain("the egress proxy [::1]:1080 cannot be reached: HttpRequestException");
    }

    [Fact]
    public async Task A_request_whose_proxy_name_does_not_resolve_logs_the_proxy_at_the_handler()
    {
        var logs = new RecordingLoggerFactory();
        using var invoker = LogInvoker(logs, new FakeTimeProvider(), "egress-proxy.invalid", false, new HttpRequestException(HttpRequestError.NameResolutionError, "no such host"));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => Guarded.For(invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://granted.test:8080/"), TestContext.Current.CancellationToken), "the failure"));

        var line = logs.Entries.Where(entry => entry.Category == "plugin").Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning);
        line.Message.Should().Contain("the egress proxy egress-proxy.invalid:1080 cannot be reached: HttpRequestException");
    }

    [Fact]
    public async Task A_cancelled_request_logs_nothing_as_before()
    {
        await using var rig = new EgressRig(_ => SocksAnswer.Refuse(RecordingSocksServer.NotAllowed));
        using var client = rig.Egress.CreateHttpClient();
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Guarded.For(client.GetAsync("http://granted.test:8080/", cancelled.Token), "the cancellation"));

        rig.Logs.Entries.Where(entry => entry.Category == "plugin").Should().BeEmpty();
    }

    [Fact]
    public async Task A_timeout_that_is_not_the_callers_logs_both_possibilities_in_a_pool_that_connects_from_outside()
    {
        var logs = new RecordingLoggerFactory();
        using var invoker = LogInvoker(logs, new FakeTimeProvider(), "127.0.0.1", true, ProbeTimeout());

        await Assert.ThrowsAsync<TaskCanceledException>(
            () => Guarded.For(invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://granted.test:8080/secret-segment"), TestContext.Current.CancellationToken), "the failure"));

        var line = logs.Entries.Where(entry => entry.Category == "plugin").Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning);
        line.Message.Should().Be(
            $"Plugin HTTP GET granted.test/<redacted:{RedactedSegment(line.Message)}> failed (timed out: the egress proxy 127.0.0.1:1080 or the target did not answer) after 0ms (reported by the plugin process)");
        line.Exception.Should().BeNull();
    }

    [Fact]
    public async Task A_timeout_that_is_not_the_callers_names_an_ipv6_proxy_in_brackets()
    {
        var logs = new RecordingLoggerFactory();
        using var invoker = LogInvoker(logs, new FakeTimeProvider(), "::1", true, ProbeTimeout());

        await Assert.ThrowsAsync<TaskCanceledException>(
            () => Guarded.For(invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://granted.test:8080/"), TestContext.Current.CancellationToken), "the failure"));

        logs.Entries.Where(entry => entry.Category == "plugin").Should().ContainSingle()
            .Which.Message.Should().Contain("the egress proxy [::1]:1080 or the target did not answer");
    }

    [Fact]
    public async Task A_timeout_in_the_default_pool_logs_nothing_as_before()
    {
        var logs = new RecordingLoggerFactory();
        using var invoker = LogInvoker(logs, new FakeTimeProvider(), "127.0.0.1", false, ProbeTimeout());

        await Assert.ThrowsAsync<TaskCanceledException>(
            () => Guarded.For(invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://granted.test:8080/"), TestContext.Current.CancellationToken), "the failure"));

        logs.Entries.Where(entry => entry.Category == "plugin").Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancellation_by_the_caller_logs_nothing_in_a_pool_that_connects_from_outside()
    {
        var logs = new RecordingLoggerFactory();
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await cancelled.CancelAsync();
        using var invoker = LogInvoker(logs, new FakeTimeProvider(), "127.0.0.1", true, new TaskCanceledException("The request was cancelled.", new TimeoutException(), cancelled.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Guarded.For(invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://granted.test:8080/"), cancelled.Token), "the cancellation"));

        logs.Entries.Where(entry => entry.Category == "plugin").Should().BeEmpty();
    }

    [Fact]
    public async Task A_timeout_that_is_not_the_callers_through_the_egress_of_a_pool_that_connects_from_outside_logs_the_timeout()
    {
        await using var rig = new EgressRig(_ => SocksAnswer.Refuse(RecordingSocksServer.NotAllowed), connectsFromOutside: true, transport: TimeoutTransport);
        using var client = rig.Egress.CreateHttpClient();

        await Assert.ThrowsAsync<TaskCanceledException>(
            () => Guarded.For(client.GetAsync("http://granted.test:8080/secret-segment", TestContext.Current.CancellationToken), "the failure"));

        var line = rig.Logs.Entries.Where(entry => entry.Category == "plugin").Should().ContainSingle().Subject;
        line.Level.Should().Be(LogLevel.Warning);
        line.Message.Should().Be(
            $"Plugin HTTP GET granted.test/<redacted:{RedactedSegment(line.Message)}> failed (timed out: the egress proxy 127.0.0.1:{rig.Socks.Port} or the target did not answer) after 0ms (reported by the plugin process)");
        line.Exception.Should().BeNull();
    }

    [Fact]
    public async Task A_timeout_that_is_not_the_callers_through_the_egress_of_the_default_pool_logs_nothing()
    {
        await using var rig = new EgressRig(_ => SocksAnswer.Refuse(RecordingSocksServer.NotAllowed), connectsFromOutside: false, transport: TimeoutTransport);
        using var client = rig.Egress.CreateHttpClient();

        await Assert.ThrowsAsync<TaskCanceledException>(
            () => Guarded.For(client.GetAsync("http://granted.test:8080/", TestContext.Current.CancellationToken), "the failure"));

        rig.Logs.Entries.Where(entry => entry.Category == "plugin").Should().BeEmpty();
    }

    [Fact]
    public async Task A_bare_ipv6_proxy_host_configures_the_chain_with_a_bracketed_proxy_that_the_line_names()
    {
        Uri? proxied = null;
        await using var rig = new EgressRig(
            _ => SocksAnswer.Refuse(RecordingSocksServer.NotAllowed),
            proxyHost: "::1",
            connectsFromOutside: true,
            transport: sockets =>
            {
                proxied = sockets.Proxy?.GetProxy(new Uri("http://granted.test:8080/"));
                return TimeoutTransport(sockets);
            });
        using var client = rig.Egress.CreateHttpClient();

        await Assert.ThrowsAsync<TaskCanceledException>(
            () => Guarded.For(client.GetAsync("http://granted.test:8080/", TestContext.Current.CancellationToken), "the failure"));

        (proxied?.Scheme, proxied?.Host, proxied?.Port).Should().Be(("socks5", "[::1]", rig.Settings.ProxyPort));
        rig.Logs.Entries.Where(entry => entry.Category == "plugin").Should().ContainSingle()
            .Which.Message.Should().Contain($"the egress proxy [::1]:{rig.Settings.ProxyPort} or the target did not answer");
    }

    private static HttpMessageHandler TimeoutTransport(SocketsHttpHandler sockets)
    {
        sockets.Dispose();
        return new ThrowingHandler(ProbeTimeout());
    }

    private static TaskCanceledException ProbeTimeout() => new("The request timed out.", new TimeoutException());

    private static HttpMessageInvoker LogInvoker(RecordingLoggerFactory logs, TimeProvider time, string proxyHost, bool connectsFromOutside, Exception failure) =>
        new(new PoolHttpCallLogHandler(logs.CreateLogger("plugin"), time, proxyHost, 1080, connectsFromOutside: connectsFromOutside) { InnerHandler = new ThrowingHandler(failure) });

    private sealed class ThrowingHandler(Exception failure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw failure;
    }

    private static string RedactedSegment(string message) => RedactedPattern().Match(message).Groups[1].Value;

    [GeneratedRegex("<redacted:([0-9a-f]{8})>")]
    private static partial Regex RedactedPattern();

    [Fact]
    public async Task A_cancelled_call_logs_nothing()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var http = new LoopbackHttpServer(async _ =>
        {
            await release.Task;
            return ServedResponse.Ok();
        });
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(http.EndPoint));
        using var client = rig.Egress.CreateHttpClient();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        try
        {
            var call = client.GetAsync($"http://granted.test:{http.Port}/", cancellation.Token);
            await http.WaitForRequestsAsync(1);

            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Guarded.For(call, "the cancellation"));
            rig.Logs.Entries.Where(entry => entry.Category == "plugin").Should().BeEmpty();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task A_pinned_host_is_accepted_by_its_pin_and_no_other_certificate()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer("granted.test");
        await using var tls = new LoopbackTlsServer(leaf);
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(new IPEndPoint(IPAddress.Loopback, tls.Port)));
        rig.Backend.RootsPem = ca.Pem;
        var url = $"https://granted.test:{tls.Port}/";
        using var pinned = rig.Egress.CreateHttpClient(Pins("granted.test", Convert.ToHexString(SHA256.HashData(leaf.RawData))));
        using var wrongPin = rig.Egress.CreateHttpClient(Pins("granted.test", new string('0', 64)));
        using var unpinned = rig.Egress.CreateHttpClient();

        var accepted = await Guarded.For(pinned.GetStringAsync(url, TestContext.Current.CancellationToken), "the pinned response");
        await Assert.ThrowsAsync<HttpRequestException>(() => Guarded.For(wrongPin.GetStringAsync(url, TestContext.Current.CancellationToken), "the wrong pin"));
        var viaRoots = await Guarded.For(unpinned.GetStringAsync(url, TestContext.Current.CancellationToken), "the unpinned response");

        (accepted, viaRoots).Should().Be(("OK", "OK"));
        tls.Requests.Should().Be(2);
        await rig.Backend.WaitForCallsAsync(EgressTargets.TlsAccepted, 2);
        await rig.Backend.WaitForCallsAsync(EgressTargets.TlsRejected, 1);
        rig.Backend.Requests<TlsAcceptedRequest>(EgressTargets.TlsAccepted)
            .Should().OnlyContain(report => report.Host == "granted.test" && report.Port == tls.Port && report.InstanceId == rig.InstanceId);
        rig.Backend.Requests<TlsRejectedRequest>(EgressTargets.TlsRejected).Should().ContainSingle()
            .Which.Should().Match<TlsRejectedRequest>(report => report.Host == "granted.test" && report.Port == tls.Port && report.InstanceId == rig.InstanceId);
    }

    [Fact]
    public async Task Each_connection_validates_the_certificate_again()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer("granted.test");
        await using var tls = new LoopbackTlsServer(leaf);
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(new IPEndPoint(IPAddress.Loopback, tls.Port)));
        rig.Backend.RootsPem = ca.Pem;
        using var client = rig.Egress.CreateHttpClient();
        var url = $"https://granted.test:{tls.Port}/";

        var first = await Guarded.For(client.GetStringAsync(url, TestContext.Current.CancellationToken), "the first response");
        var second = await Guarded.For(client.GetStringAsync(url, TestContext.Current.CancellationToken), "the second response");

        (first, second).Should().Be(("OK", "OK"));
        tls.Requests.Should().Be(2);
        (await rig.Socks.WaitForConnectionsAsync(2)).Should().HaveCount(2);
        tls.ResumptionOffers.Should().Be(0, "no connection may skip the validation by resuming a session");
        rig.Backend.Requests<InstanceRef>(EgressTargets.TlsRoots).Should().HaveCount(1);
    }

    [Fact]
    public async Task Clients_without_pins_share_their_connections()
    {
        await using var http = new LoopbackHttpServer(_ => ServedResponse.Ok());
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(http.EndPoint));
        using var first = rig.Egress.CreateHttpClient();
        using var second = rig.Egress.CreateHttpClient();
        var url = $"http://granted.test:{http.Port}/";

        await Guarded.For(first.GetStringAsync(url, TestContext.Current.CancellationToken), "the first response");
        await Guarded.For(second.GetStringAsync(url, TestContext.Current.CancellationToken), "the second response");

        http.Requests.Should().HaveCount(2);
        rig.Socks.Connections.Should().ContainSingle();
    }

    [Fact]
    public async Task A_client_with_pins_owns_its_connections_and_closes_them_when_disposed()
    {
        await using var http = new LoopbackHttpServer(_ => ServedResponse.Ok());
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(http.EndPoint));
        using var shared = rig.Egress.CreateHttpClient();
        var url = $"http://granted.test:{http.Port}/";
        await Guarded.For(shared.GetStringAsync(url, TestContext.Current.CancellationToken), "the shared response");
        var owned = rig.Egress.CreateHttpClient(Pins("other.test", new string('0', 64)));
        await Guarded.For(owned.GetStringAsync(url, TestContext.Current.CancellationToken), "the owned response");
        var connections = await rig.Socks.WaitForConnectionsAsync(2);

        owned.Dispose();

        await connections[1].WaitClosedAsync();
        await Guarded.For(shared.GetStringAsync(url, TestContext.Current.CancellationToken), "the shared response after the owned client was disposed");
        rig.Socks.Connections.Should().HaveCount(2);
    }

    [Fact]
    public async Task Disposing_the_host_services_closes_the_shared_connections()
    {
        await using var http = new LoopbackHttpServer(_ => ServedResponse.Ok());
        await using var rig = new EgressRig(_ => SocksAnswer.Relay(http.EndPoint));
        var request = new CreateInstanceRequest(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(), new ScopeGrant("type", "path", "sha", "replica", [], true, [], 0, [HostFacades.HttpEgress, HostFacades.TlsTrust], rig.Settings, 10_000, null));
        var services = TestIdentity.Services(request, rig.Backend, TimeProvider.System, rig.Logs);
        try
        {
            var egress = services.TryGet<IHttpEgress>()!;
            using var client = egress.CreateHttpClient();
            await Guarded.For(client.GetStringAsync($"http://granted.test:{http.Port}/", TestContext.Current.CancellationToken), "the response");
            var connection = (await rig.Socks.WaitForConnectionsAsync(1)).Single();

            await services.DisposeAsync();

            await connection.WaitClosedAsync();
            var afterwards = () => egress.CreateHttpClient();
            afterwards.Should().Throw<ObjectDisposedException>();
        }
        finally
        {
            await services.DisposeAsync();
        }
    }

    private static bool CanBindIpv6Loopback()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static PluginHttpClientOptions Pins(string host, string thumbprint) =>
        new()
        {
            TrustedCertificates = new Dictionary<string, PluginTrustedCertificate>
            {
                [host] = new() { Sha256Thumbprints = [thumbprint] },
            },
        };

    [GeneratedRegex(@"^Plugin HTTP GET granted\.test/<redacted:[0-9a-f]{8}> -> 200 in 250ms \(reported by the plugin process\)$")]
    private static partial Regex RedactedLine();

    private static string RedactedWarning(string error) =>
        $@"^Plugin HTTP GET granted\.test/<redacted:[0-9a-f]{{8}}> failed \({error}\) after 0ms \(reported by the plugin process\)$";
}
