using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class PluginEgressAddressRuleTests
{
    private const string Host = "device.example";
    private const int Port = 8899;

    public enum Grant
    {
        Fixed,
        OwnerTyped,
        AnyHost,
        FixedOnOperatorPrivateHosts,
        FixedWithOperatorAddress,
    }

    private static SsrfGuard Guard(Grant grant, string address)
    {
        var options = new TestAllowlist();
        if (grant == Grant.FixedOnOperatorPrivateHosts)
            options.AllowedPrivateHosts.Add(Host);
        if (grant == Grant.FixedWithOperatorAddress)
            options.AllowedAddresses.Add(IPAddress.Parse(address.Split('%')[0]));
        return new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
            HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(options));
    }

    private static PluginEgressScope Scope(Grant grant) => grant switch
    {
        Grant.AnyHost => PluginEgressScope.FromGrant(PluginHostScope.FromTokens([PluginHostScope.AnyHostToken])),
        Grant.OwnerTyped => PluginEgressScope.Of(
            [new PluginEgressEntry(SsrfHostPattern.TryParse(Host)!, PluginEgressEntryOrigin.OwnerTyped)]),
        _ => PluginEgressScope.FromGrant(PluginHostScope.FromTokens([Host])),
    };

    [Theory]
    [InlineData("127.0.0.1", Grant.AnyHost, false, true)]
    [InlineData("127.10.20.30", Grant.OwnerTyped, false, true)]
    [InlineData("::1", Grant.AnyHost, false, true)]
    [InlineData("::ffff:127.0.0.1", Grant.AnyHost, false, true)]
    [InlineData("169.254.169.254", Grant.AnyHost, false, true)]
    [InlineData("::ffff:169.254.169.254", Grant.OwnerTyped, false, true)]
    [InlineData("fe80::1", Grant.AnyHost, false, true)]
    [InlineData("0.0.0.0", Grant.AnyHost, false, true)]
    [InlineData("0.1.2.3", Grant.AnyHost, false, true)]
    [InlineData("::", Grant.AnyHost, false, true)]
    [InlineData("100.64.0.1", Grant.AnyHost, false, true)]
    [InlineData("100.127.255.255", Grant.AnyHost, false, true)]
    [InlineData("::ffff:100.64.0.1", Grant.AnyHost, false, true)]
    [InlineData("224.0.0.251", Grant.AnyHost, false, true)]
    [InlineData("239.255.255.250", Grant.AnyHost, false, true)]
    [InlineData("::ffff:224.0.0.1", Grant.AnyHost, false, true)]
    [InlineData("ff02::fb", Grant.AnyHost, false, true)]
    [InlineData("::1%1", Grant.AnyHost, false, true)]
    [InlineData("::1%2", Grant.AnyHost, false, true)]
    [InlineData("::%1", Grant.AnyHost, false, true)]
    [InlineData("::ffff:127.0.0.1%1", Grant.AnyHost, false, true)]
    [InlineData("fe80::1%2", Grant.AnyHost, false, true)]
    [InlineData("::7f00:1", Grant.AnyHost, false, true)]
    [InlineData("64:ff9b::7f00:1", Grant.AnyHost, false, true)]
    [InlineData("64:ff9b::a9fe:a9fe", Grant.AnyHost, false, true)]
    [InlineData("64:ff9b:1::a9fe:a9fe", Grant.AnyHost, false, true)]
    [InlineData("2002:7f00:1::1", Grant.AnyHost, false, true)]
    [InlineData("2002:a9fe:a9fe::1", Grant.OwnerTyped, true, true)]
    [InlineData("::1%1", Grant.FixedWithOperatorAddress, false, false)]
    [InlineData("2001:db8::1%1", Grant.Fixed, true, false)]
    [InlineData("64:ff9b::5db8:d822", Grant.Fixed, true, false)]
    [InlineData("2002:5db8:d822::1", Grant.Fixed, true, false)]
    [InlineData("64:ff9b::c0a8:114", Grant.Fixed, false, false)]
    [InlineData("64:ff9b::c0a8:114", Grant.Fixed, true, true)]
    [InlineData("64:ff9b:1::c0a8:114", Grant.Fixed, true, true)]
    [InlineData("64:ff9b:1:808:8:800::", Grant.Fixed, true, false)]
    [InlineData("64:ff9b:1:0:1:203:a00:0", Grant.Fixed, true, false)]
    [InlineData("2002:c0a8:114::1", Grant.Fixed, true, true)]
    [InlineData("2002:c0a8:114::1", Grant.OwnerTyped, true, false)]
    [InlineData("::c0a8:114", Grant.Fixed, true, true)]
    [InlineData("fec0::20", Grant.Fixed, true, true)]
    [InlineData("fec0::20", Grant.Fixed, false, false)]
    [InlineData("127.0.0.1", Grant.FixedOnOperatorPrivateHosts, false, true)]
    [InlineData("127.0.0.1", Grant.FixedWithOperatorAddress, false, false)]
    [InlineData("::1", Grant.FixedWithOperatorAddress, false, false)]
    [InlineData("169.253.255.255", Grant.Fixed, false, false)]
    [InlineData("100.63.255.255", Grant.Fixed, false, false)]
    [InlineData("100.128.0.1", Grant.Fixed, false, false)]
    [InlineData("223.255.255.255", Grant.Fixed, false, false)]
    [InlineData("1.0.0.1", Grant.Fixed, false, false)]
    [InlineData("fe7f::1", Grant.Fixed, false, false)]
    [InlineData("10.0.0.1", Grant.Fixed, false, false)]
    [InlineData("172.16.0.1", Grant.Fixed, false, false)]
    [InlineData("172.31.255.255", Grant.Fixed, false, false)]
    [InlineData("192.168.1.20", Grant.Fixed, false, false)]
    [InlineData("::ffff:192.168.1.20", Grant.Fixed, false, false)]
    [InlineData("fc00::1", Grant.Fixed, false, false)]
    [InlineData("fd12:3456::20", Grant.Fixed, false, false)]
    [InlineData("192.168.1.20", Grant.Fixed, true, true)]
    [InlineData("10.0.0.1", Grant.Fixed, true, true)]
    [InlineData("::ffff:172.16.0.1", Grant.Fixed, true, true)]
    [InlineData("fd12:3456::20", Grant.Fixed, true, true)]
    [InlineData("192.168.1.20", Grant.OwnerTyped, true, false)]
    [InlineData("::ffff:172.16.0.1", Grant.OwnerTyped, true, false)]
    [InlineData("fd12:3456::20", Grant.OwnerTyped, true, false)]
    [InlineData("192.168.1.20", Grant.AnyHost, true, false)]
    [InlineData("fd12:3456::20", Grant.AnyHost, true, false)]
    [InlineData("192.168.1.20", Grant.FixedOnOperatorPrivateHosts, true, false)]
    [InlineData("192.168.1.20", Grant.FixedWithOperatorAddress, true, false)]
    [InlineData("127.0.0.1", Grant.OwnerTyped, true, true)]
    [InlineData("93.184.216.34", Grant.Fixed, true, false)]
    [InlineData("fd00:ec2::254", Grant.AnyHost, false, true)]
    [InlineData("fd20:ce::254", Grant.OwnerTyped, false, true)]
    [InlineData("fd00:c1::a9fe:a9fe", Grant.AnyHost, false, true)]
    [InlineData("fd00:a9fe:a9fe::1", Grant.AnyHost, false, true)]
    [InlineData("192.0.0.192", Grant.AnyHost, false, true)]
    [InlineData("168.63.129.16", Grant.AnyHost, false, true)]
    [InlineData("::ffff:192.0.0.192", Grant.AnyHost, false, true)]
    [InlineData("fd00:ec2::254", Grant.FixedOnOperatorPrivateHosts, false, true)]
    [InlineData("fd00:ec2::254", Grant.FixedWithOperatorAddress, false, false)]
    [InlineData("fd00:ec2::253", Grant.Fixed, false, false)]
    [InlineData("fd20:ce::253", Grant.Fixed, false, false)]
    [InlineData("192.0.0.191", Grant.Fixed, false, false)]
    [InlineData("255.255.255.255", Grant.AnyHost, false, true)]
    [InlineData("240.0.0.1", Grant.Fixed, false, false)]
    [InlineData("240.0.0.1", Grant.Fixed, true, true)]
    [InlineData("2606:4700::1111", Grant.Fixed, true, false)]
    public void A_resolved_address_is_refused_by_its_class_the_admitting_entry_and_the_tightening(
        string address, Grant grant, bool lanOnlyThroughOwnerAddresses, bool refused)
    {
        var policy = new PluginConnectPolicy(Scope(grant), lanOnlyThroughOwnerAddresses);

        Guard(grant, address).IsPluginConnectBlocked(policy, Host, Port, IPAddress.Parse(address))
            .Should().Be(refused);
    }

    private static (TcpListener Listener, int Port) StartLoopbackHttp()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var buffer = new byte[2048];
                await stream.ReadAsync(buffer);
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                await stream.FlushAsync();
            }
            catch (Exception)
            {
                return;
            }
        });
        return (listener, port);
    }

    private static SsrfGuard GuardFor(TestAllowlist options) =>
        new(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(options));

    private static PluginConnectPolicy AnyHost =>
        new(PluginEgressScope.FromGrant(PluginHostScope.FromTokens([PluginHostScope.AnyHostToken])), LanOnlyThroughOwnerAddresses: false);

    [Fact]
    public async Task A_plugin_handler_granted_any_host_is_refused_loopback_at_connect()
    {
        var (listener, port) = StartLoopbackHttp();
        try
        {
            var options = new TestAllowlist { AllowedPrivateHosts = { "127.0.0.1" } };
            using var handler = GuardFor(options).CreateGuardedHandler(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), allowAutoRedirect: false, pluginEgress: AnyHost);
            using var http = new HttpClient(handler);

            var act = () => http.GetAsync($"http://127.0.0.1:{port}/");

            (await act.Should().ThrowAsync<HttpRequestException>()).WithInnerException<SsrfBlockedException>()
                .Which.Reason.Should().Be(SsrfBlockReason.BlockedPrivateIp);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Theory]
    [InlineData("[::1%251]", false, true)]
    [InlineData("[::%251]", false, true)]
    [InlineData("[::ffff:127.0.0.1%251]", false, true)]
    [InlineData("[::ffff:127.0.0.1%251]", true, false)]
    public async Task A_plugin_handler_judges_a_zoned_literal_by_its_address(string host, bool loopbackListed, bool refused)
    {
        var (listener, port) = StartLoopbackHttp();
        try
        {
            var options = new TestAllowlist();
            if (loopbackListed)
                options.AllowedAddresses.Add(IPAddress.Loopback);
            using var handler = GuardFor(options).CreateGuardedHandler(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), allowAutoRedirect: false, pluginEgress: AnyHost);
            using var http = new HttpClient(handler);

            var send = () => http.GetAsync($"http://{host}:{port}/");

            if (refused)
                (await send.Should().ThrowAsync<HttpRequestException>()).WithInnerException<SsrfBlockedException>()
                    .Which.Reason.Should().Be(SsrfBlockReason.BlockedPrivateIp);
            else
                (await send()).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Theory]
    [InlineData("[::1%251]")]
    [InlineData("[::%251]")]
    [InlineData("[::ffff:127.0.0.1%251]")]
    [InlineData("[fe80::1%251]")]
    [InlineData("::1")]
    [InlineData("127.0.0.1")]
    public async Task A_plugin_connect_judges_an_address_literal_without_asking_the_resolver(string host)
    {
        var resolverAsked = false;
        var guard = new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
            HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(new TestAllowlist()))
        {
            ResolveHost = (_, _) =>
            {
                resolverAsked = true;
                return Task.FromResult(Array.Empty<IPAddress>());
            },
        };

        var connect = () => guard.ConnectCheckedAsync(host, Port, new PluginConnectPolicy(
            PluginEgressScope.FromGrant(PluginHostScope.FromTokens([PluginHostScope.AnyHostToken])),
            LanOnlyThroughOwnerAddresses: false), CancellationToken.None);

        (await connect.Should().ThrowAsync<SsrfBlockedException>()).Which.Reason.Should().Be(SsrfBlockReason.BlockedPrivateIp);
        resolverAsked.Should().BeFalse();
    }

    [Fact]
    public async Task A_plugin_handler_reaches_loopback_the_operator_lists_by_address()
    {
        var (listener, port) = StartLoopbackHttp();
        try
        {
            var options = new TestAllowlist { AllowedAddresses = { IPAddress.Loopback } };
            using var handler = GuardFor(options).CreateGuardedHandler(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), allowAutoRedirect: false, pluginEgress: AnyHost);
            using var http = new HttpClient(handler);

            var response = await http.GetAsync($"http://127.0.0.1:{port}/");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            listener.Stop();
        }
    }
}
