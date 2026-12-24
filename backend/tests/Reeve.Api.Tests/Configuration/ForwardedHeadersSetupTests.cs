using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Api.Configuration;

namespace Reeve.Api.Tests.Configuration;

public sealed class ForwardedHeadersSetupTests
{
    private const string Client = "203.0.113.7";
    private const string Proxy = "10.0.0.5";

    private static IConfiguration Config(params (string Key, string Value)[] entries) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)))
            .Build();

    private static readonly IConfiguration TrustsProxy = Config(
        ("ForwardedHeaders:Enabled", "true"),
        ("ForwardedHeaders:KnownProxies:0", Proxy));

    private static readonly IConfiguration CdnHeader = Config(
        ("ForwardedHeaders:Enabled", "true"),
        ("ForwardedHeaders:KnownProxies:0", Proxy),
        ("ForwardedHeaders:ForwardedForHeaderName", "CF-Connecting-IP"));

    private static async Task<HttpContext> SendAsync(
        IConfiguration configuration, string peer, string? forwardedFor, string? originalFor = null, string? forwardedProto = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (forwardedFor is not null)
        {
            context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        }

        if (originalFor is not null)
        {
            context.Request.Headers["X-Original-For"] = originalFor;
        }

        if (forwardedProto is not null)
        {
            context.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
        }

        return await RunAsync(configuration, context);
    }

    private static async Task<HttpContext> RunAsync(IConfiguration configuration, HttpContext context)
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseClientAddress(configuration, NullLogger.Instance);
        await app.Build()(context);

        return context;
    }

    [Fact]
    public async Task A_trusted_proxy_names_the_client()
    {
        var context = await SendAsync(TrustsProxy, Proxy, Client);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(Client));
    }

    [Fact]
    public async Task An_untrusted_peer_cannot_name_another_address()
    {
        var context = await SendAsync(TrustsProxy, "198.51.100.9", Client);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("198.51.100.9"));
    }

    [Fact]
    public async Task A_client_cannot_prepend_an_address_through_a_trusted_proxy()
    {
        var trustsNetwork = Config(("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:KnownNetworks:0", "10.0.0.0/8"));

        var context = await SendAsync(trustsNetwork, Proxy, $"192.0.2.1, {Client}");

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(Client));
    }

    [Fact]
    public async Task Two_counted_hops_reach_the_address_the_edge_appended_when_the_hop_between_is_trusted()
    {
        var twoHops = Config(("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:ForwardLimit", "2"));

        var context = await SendAsync(twoHops, "10.1.0.9", $"192.0.2.1, {Client}, 192.168.1.50");

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(Client));
    }

    [Fact]
    public async Task With_two_counted_hops_and_no_edge_proxy_a_public_client_cannot_name_another_address()
    {
        var twoHops = Config(("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:ForwardLimit", "2"));

        var context = await SendAsync(twoHops, "172.18.0.3", $"192.0.2.1, {Client}");

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(Client));
    }

    [Fact]
    public async Task With_two_counted_hops_a_tls_proxy_on_the_bridge_gateway_names_the_client()
    {
        var twoHops = Config(("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:ForwardLimit", "2"));

        var context = await SendAsync(twoHops, "172.18.0.3", $"{Client}, 172.18.0.1");

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(Client));
    }

    [Theory]
    [InlineData("1", Client)]
    [InlineData("2", $"{Client}, 172.18.0.1")]
    [InlineData("1", $"{Client}, 172.18.0.1")]
    [InlineData("3", $"{Client}, 172.18.0.1, 172.18.0.4")]
    public async Task The_scheme_named_once_by_the_edge_is_honoured_however_many_hops_follow(string forwardLimit, string forwardedFor)
    {
        var configuration = Config(("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:ForwardLimit", forwardLimit));

        var context = await SendAsync(configuration, "172.18.0.3", forwardedFor, forwardedProto: "https");

        context.Request.IsHttps.Should().BeTrue();
    }

    [Fact]
    public async Task An_untrusted_peer_cannot_name_the_scheme()
    {
        var context = await SendAsync(TrustsProxy, "198.51.100.9", Client, forwardedProto: "https");

        context.Request.IsHttps.Should().BeFalse();
    }

    [Fact]
    public async Task An_untrusted_hop_stops_the_unwinding_however_many_hops_are_counted()
    {
        var twoHops = Config(
            ("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:ForwardLimit", "2"), ("ForwardedHeaders:TrustedNetworks", "10.0.0.0/8"));

        var context = await SendAsync(twoHops, Proxy, $"{Client}, 198.51.100.50");

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("198.51.100.50"));
    }

    [Theory]
    [InlineData("1", "203.0.113.7, 172.18.0.1", true)]
    [InlineData("1", "192.168.1.20, 10.0.0.9", true)]
    [InlineData("2", "203.0.113.7, 172.18.0.1", false)]
    [InlineData("1", "203.0.113.7", false)]
    [InlineData("1", "192.168.1.50", false)]
    [InlineData("1", "192.0.2.1, 203.0.113.7", false)]
    public async Task A_trusted_hop_counted_as_the_client_with_entries_left_reads_as_an_uncounted_proxy(
        string forwardLimit, string forwardedFor, bool expected)
    {
        var configuration = Config(("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:ForwardLimit", forwardLimit));
        var options = ForwardedHeadersSetup.Build(configuration)!;

        var context = await SendAsync(configuration, "172.18.0.3", forwardedFor);

        ForwardedHeadersSetup.TrustedHopCountedAsClient(context, "X-Forwarded-For", options).Should().Be(expected);
    }

    [Fact]
    public async Task A_trusted_peer_whose_forwarded_header_does_not_parse_does_not_read_as_an_uncounted_proxy()
    {
        var configuration = Config(("ForwardedHeaders:Enabled", "true"));
        var options = ForwardedHeadersSetup.Build(configuration)!;

        var context = await SendAsync(configuration, "172.18.0.3", "not-an-address");

        ForwardedHeadersSetup.TrustedHopCountedAsClient(context, "X-Forwarded-For", options).Should().BeFalse();
    }

    [Fact]
    public async Task A_configured_client_header_names_the_client_and_X_Forwarded_For_is_not_read()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(Proxy);
        context.Request.Headers["CF-Connecting-IP"] = Client;
        context.Request.Headers["X-Forwarded-For"] = "192.0.2.1";

        await RunAsync(CdnHeader, context);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(Client));
    }

    [Fact]
    public async Task With_a_configured_client_header_X_Forwarded_For_alone_names_nobody()
    {
        var context = await SendAsync(CdnHeader, Proxy, Client);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(Proxy));
    }

    [Fact]
    public async Task A_configured_client_header_from_an_untrusted_peer_reads_as_unhonoured()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.9");
        context.Request.Headers["CF-Connecting-IP"] = Client;

        await RunAsync(CdnHeader, context);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("198.51.100.9"));
        ForwardedHeadersSetup.ForwardedForWasIgnored(context, ForwardedHeadersSetup.ForwardedForHeaderName(CdnHeader)).Should().BeTrue();
    }

    [Theory]
    [InlineData("wss", true)]
    [InlineData("WSS", true)]
    [InlineData("https", true)]
    [InlineData("ws", false)]
    [InlineData("http", false)]
    [InlineData(null, false)]
    public async Task A_socket_a_trusted_proxy_took_over_tls_counts_as_https(string? forwardedProto, bool https)
    {
        var context = await SendAsync(TrustsProxy, Proxy, Client, forwardedProto: forwardedProto);

        context.Request.IsHttps.Should().Be(https);
    }

    [Fact]
    public async Task An_untrusted_peer_cannot_make_its_socket_count_as_https()
    {
        var context = await SendAsync(TrustsProxy, "198.51.100.9", Client, forwardedProto: "wss");

        context.Request.IsHttps.Should().BeFalse();
    }

    [Fact]
    public async Task A_socket_does_not_count_as_https_unless_forwarded_headers_are_enabled()
    {
        var context = await SendAsync(
            Config(("ForwardedHeaders:KnownProxies:0", Proxy)), Proxy, Client, forwardedProto: "wss");

        context.Request.IsHttps.Should().BeFalse();
    }

    [Fact]
    public async Task Forwarded_headers_are_ignored_unless_enabled()
    {
        var context = await SendAsync(Config(("ForwardedHeaders:KnownProxies:0", Proxy)), Proxy, Client);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(Proxy));
    }

    [Theory]
    [InlineData("10.42.0.17")]
    [InlineData("172.18.0.3")]
    [InlineData("192.168.1.20")]
    [InlineData("127.0.0.1")]
    [InlineData("::ffff:10.42.0.17")]
    [InlineData("fd00:1::5")]
    public async Task With_no_trust_list_a_private_peer_names_the_client(string peer)
    {
        var context = await SendAsync(Config(("ForwardedHeaders:Enabled", "true")), peer, Client);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(Client));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task With_no_trust_list_a_public_peer_cannot_name_another_address(string? trustedNetworks)
    {
        var configuration = trustedNetworks is null
            ? Config(("ForwardedHeaders:Enabled", "true"))
            : Config(("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:TrustedNetworks", trustedNetworks));

        var context = await SendAsync(configuration, "198.51.100.9", Client);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("198.51.100.9"));
    }

    [Fact]
    public async Task An_empty_trusted_networks_value_keeps_the_default()
    {
        var context = await SendAsync(
            Config(("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:TrustedNetworks", " ")), Proxy, Client);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(Client));
    }

    [Theory]
    [InlineData("192.0.2.10")]
    [InlineData("198.51.100.4")]
    public async Task Configured_trusted_networks_are_honoured(string peer)
    {
        var configuration = Config(
            ("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:TrustedNetworks", "192.0.2.0/24, 198.51.100.4"));

        var context = await SendAsync(configuration, peer, Client);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(Client));
    }

    [Fact]
    public async Task Configured_trusted_networks_replace_the_default()
    {
        var configuration = Config(("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:TrustedNetworks", "192.0.2.0/24"));

        var context = await SendAsync(configuration, Proxy, Client);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(Proxy));
    }

    [Fact]
    public async Task A_narrowed_trust_list_no_longer_trusts_loopback()
    {
        var configuration = Config(("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:TrustedNetworks", "192.0.2.0/24"));

        var context = await SendAsync(configuration, "127.0.0.1", Client);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Loopback);
    }

    [Fact]
    public async Task A_known_proxy_replaces_the_default()
    {
        var context = await SendAsync(TrustsProxy, "10.0.0.6", Client);

        context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse("10.0.0.6"));
    }

    [Theory]
    [InlineData("ForwardedHeaders:KnownProxies:0", "proxy.internal")]
    [InlineData("ForwardedHeaders:KnownProxies:0", "10.0.0.0/8")]
    [InlineData("ForwardedHeaders:KnownNetworks:0", "10.0.0.5")]
    [InlineData("ForwardedHeaders:KnownNetworks:0", "10.0.0.0/33")]
    [InlineData("ForwardedHeaders:TrustedNetworks", "proxy.internal")]
    [InlineData("ForwardedHeaders:TrustedNetworks", "10.0.0.0/33")]
    public void An_entry_that_does_not_parse_fails_the_boot(string key, string value)
    {
        var build = () => ForwardedHeadersSetup.Build(Config(("ForwardedHeaders:Enabled", "true"), (key, value)));

        build.Should().Throw<InvalidOperationException>().WithMessage($"*{value}*");
    }

    [Fact]
    public void One_bad_entry_in_a_trusted_networks_list_fails_the_boot()
    {
        var build = () => ForwardedHeadersSetup.Build(
            Config(("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:TrustedNetworks", "10.0.0.0/8, proxy.internal")));

        build.Should().Throw<InvalidOperationException>().WithMessage("*'proxy.internal'*");
    }

    [Theory]
    [InlineData("X-Original-For")]
    [InlineData("x-original-for")]
    public void A_configured_header_name_of_X_Original_For_fails_the_boot(string headerName)
    {
        var build = () => ForwardedHeadersSetup.Build(
            Config(("ForwardedHeaders:Enabled", "true"), ("ForwardedHeaders:ForwardedForHeaderName", headerName)));

        build.Should().Throw<InvalidOperationException>().WithMessage("*X-Original-For*");
    }

    [Fact]
    public async Task A_forwarded_header_from_an_untrusted_peer_reads_as_unhonoured()
    {
        var context = await SendAsync(TrustsProxy, "198.51.100.9", Client);

        ForwardedHeadersSetup.ForwardedForWasIgnored(context, "X-Forwarded-For").Should().BeTrue();
    }

    [Fact]
    public async Task A_client_cannot_make_an_ignored_forwarded_header_read_as_honoured()
    {
        var context = await SendAsync(TrustsProxy, "198.51.100.9", Client, originalFor: "198.51.100.9:443");

        ForwardedHeadersSetup.ForwardedForWasIgnored(context, "X-Forwarded-For").Should().BeTrue();
    }

    [Fact]
    public async Task A_forwarded_header_a_trusted_proxy_sent_reads_as_honoured()
    {
        var context = await SendAsync(TrustsProxy, Proxy, Client);

        ForwardedHeadersSetup.ForwardedForWasIgnored(context, "X-Forwarded-For").Should().BeFalse();
    }

    [Fact]
    public async Task A_chain_a_trusted_proxy_unwound_one_hop_of_reads_as_honoured()
    {
        var context = await SendAsync(TrustsProxy, Proxy, $"192.0.2.1, {Client}");

        ForwardedHeadersSetup.ForwardedForWasIgnored(context, "X-Forwarded-For").Should().BeFalse();
    }

    [Fact]
    public async Task A_request_without_a_forwarded_header_reads_as_honoured()
    {
        var context = await SendAsync(TrustsProxy, "198.51.100.9", forwardedFor: null);

        ForwardedHeadersSetup.ForwardedForWasIgnored(context, "X-Forwarded-For").Should().BeFalse();
    }
}
