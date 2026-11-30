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

[Collection(ProcessDefaultProxyCollection.Name)]
public sealed class PluginEgressProxyTests
{
    private static readonly IPAddress Metadata = IPAddress.Parse("169.254.169.254");

    private static (TcpListener Listener, int Port) StartProxy()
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

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_plugin_handler_checks_the_dialled_address_even_when_a_system_proxy_is_set(bool plugin, bool refused)
    {
        var (listener, port) = StartProxy();
        var previous = HttpClient.DefaultProxy;
        try
        {
            HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{port}");
            var options = new TestAllowlist { AllowedAddresses = { IPAddress.Loopback } };
            var guard = new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None,
                CertificateRejectionAlertReporter.None, allowlistProvider: TestEgressAllowlistProvider.FromOptions(options));
            var policy = plugin
                ? new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens([PluginHostScope.AnyHostToken])), false)
                : null;
            using var handler = guard.CreateGuardedHandler(
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), allowAutoRedirect: false, pluginEgress: policy);
            using var http = new HttpClient(handler);

            var send = () => http.GetAsync($"http://{Metadata}/latest/meta-data");

            if (refused)
                (await send.Should().ThrowAsync<HttpRequestException>()).WithInnerException<SsrfBlockedException>()
                    .Which.ResolvedIp.Should().Be(Metadata);
            else
                (await send()).StatusCode.Should().Be(HttpStatusCode.OK, "the core handler goes through the proxy the operator set");
        }
        finally
        {
            HttpClient.DefaultProxy = previous;
            listener.Stop();
        }
    }
}
