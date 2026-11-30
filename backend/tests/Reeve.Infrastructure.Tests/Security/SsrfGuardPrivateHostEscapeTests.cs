using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class SsrfGuardPrivateHostEscapeTests
{
    private static SsrfGuard Guard(params string[] allowedPrivateHosts)
    {
        var allowlist = new TestAllowlist { AllowedPrivateHosts = new HashSet<string>(allowedPrivateHosts) };
        return new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(allowlist));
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
                var buf = new byte[2048];
                await stream.ReadAsync(buf);
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                await stream.FlushAsync();
            }
            catch { }
        });
        return (listener, port);
    }

    [Fact]
    public async Task A_framework_handler_reaches_a_loopback_host_the_operator_allow_listed()
    {
        var (listener, port) = StartLoopbackHttp();
        try
        {
            var guard = Guard("127.0.0.1");
            using var handler = guard.CreateGuardedHandler(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5),
                allowAutoRedirect: false);
            using var http = new HttpClient(handler);

            var resp = await http.GetAsync($"http://127.0.0.1:{port}/");

            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally { listener.Stop(); }
    }

    [Theory]
    [InlineData("192.168.1.20", false, false)]
    [InlineData("127.0.0.1", false, false)]
    [InlineData("100.64.0.1", false, false)]
    [InlineData("169.254.169.254", false, true)]
    [InlineData("fe80::1", false, true)]
    [InlineData("fd00:ec2::254", false, true)]
    [InlineData("168.63.129.16", false, true)]
    [InlineData("::ffff:169.254.169.254", false, true)]
    [InlineData("169.254.169.254", true, false)]
    [InlineData("fd00:ec2::254", true, false)]
    public void An_operator_host_entry_opens_private_addresses_but_not_link_local_or_metadata_ones(
        string address, bool addressListed, bool refused)
    {
        var allowlist = new TestAllowlist { AllowedPrivateHosts = { "meta.example" } };
        if (addressListed) allowlist.AllowedAddresses.Add(IPAddress.Parse(address));
        var guard = new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None,
            CertificateRejectionAlertReporter.None, allowlistProvider: TestEgressAllowlistProvider.FromOptions(allowlist));

        guard.IsConnectBlocked(IPAddress.Parse(address), operatorHostEscape: guard.IsHostAllowed("meta.example"))
            .Should().Be(refused);
    }
}
