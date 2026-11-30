using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class SsrfGuardCookieIsolationTests
{
    [Fact]
    public async Task A_cookie_set_by_one_response_is_not_sent_on_the_next_request()
    {
        using var server = new RecordingServer(setCookie: "session=abc123; Path=/");
        using var http = Client(server);

        (await http.GetAsync(server.Url)).EnsureSuccessStatusCode();
        (await http.GetAsync(server.Url)).EnsureSuccessStatusCode();

        server.RequestHeads.Should().HaveCount(2);
        server.RequestHeads[1].Should().NotContainEquivalentOf("cookie:");
    }

    [Fact]
    public async Task An_explicit_cookie_header_is_sent_exactly_as_written()
    {
        using var server = new RecordingServer(setCookie: "session=abc123; Path=/");
        using var http = Client(server);
        using var request = new HttpRequestMessage(HttpMethod.Get, server.Url);
        request.Headers.TryAddWithoutValidation("Cookie", "a=1; b=2");

        (await http.SendAsync(request)).EnsureSuccessStatusCode();

        var cookieLines = server.RequestHeads[0].Split("\r\n").Where(l => l.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase));
        cookieLines.Should().ContainSingle().Which.Should().Be("Cookie: a=1; b=2");
    }

    private static HttpClient Client(RecordingServer server)
    {
        var guard = new SsrfGuard(
            Options.Create(new SsrfGuardOptions()),
            NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(new TestAllowlist { AllowedPrivateHosts = { "localhost" } }));
        return new HttpClient(guard.CreateGuardedHandler(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), allowAutoRedirect: false));
    }

    private sealed class RecordingServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly List<string> heads = [];

        public RecordingServer(string setCookie)
        {
            listener.Start();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        using var client = await listener.AcceptTcpClientAsync();
                        var stream = client.GetStream();
                        var head = new StringBuilder();
                        var buffer = new byte[1];
                        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)
                               && await stream.ReadAsync(buffer) == 1)
                            head.Append((char)buffer[0]);
                        lock (heads) heads.Add(head.ToString());
                        var response = $"HTTP/1.1 200 OK\r\nSet-Cookie: {setCookie}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                    }
                }
                catch (Exception) { }
            });
        }

        public string Url => $"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/";

        public IReadOnlyList<string> RequestHeads { get { lock (heads) return heads.ToArray(); } }

        public void Dispose() => listener.Stop();
    }
}
