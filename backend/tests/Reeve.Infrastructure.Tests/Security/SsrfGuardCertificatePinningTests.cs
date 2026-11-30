using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class SsrfGuardCertificatePinningTests
{
    private static X509Certificate2 SelfSignedServerCert()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var ephemeral = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), password: null);
    }

    private static string Sha256Hex(X509Certificate2 cert) => Convert.ToHexString(SHA256.HashData(cert.RawData));

    private static SsrfGuard GuardAllowingLoopback()
    {
        var allowlist = new TestAllowlist { AllowedPrivateHosts = { "localhost" } };
        return new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(allowlist));
    }

    private static HttpClient ClientWithPins(SsrfGuard guard, IReadOnlyDictionary<string, PluginTrustedCertificate> pins)
    {
        var handler = guard.CreateGuardedHandler(
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10),
            allowAutoRedirect: false, trustedCertificates: pins);
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    private sealed class TlsServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        public int Port { get; }
        public X509Certificate2 Certificate { get; }

        public TlsServer(X509Certificate2 cert)
        {
            Certificate = cert;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync(_cts.Token);
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(ct);
                    try
                    {
                        await using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                        await ssl.AuthenticateAsServerAsync(Certificate, clientCertificateRequired: false, checkCertificateRevocation: false);
                        var buf = new byte[2048];
                        _ = await ssl.ReadAsync(buf, ct);
                        var resp = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");
                        await ssl.WriteAsync(resp, ct);
                        await ssl.FlushAsync(ct);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            Certificate.Dispose();
            _cts.Dispose();
        }
    }

    [Fact]
    public async Task Pinned_self_signed_host_connects_when_thumbprint_matches()
    {
        await using var server = new TlsServer(SelfSignedServerCert());
        var pins = new Dictionary<string, PluginTrustedCertificate>
        {
            ["localhost"] = new() { Sha256Thumbprints = [Sha256Hex(server.Certificate)] },
        };
        using var client = ClientWithPins(GuardAllowingLoopback(), pins);

        var resp = await client.GetAsync($"https://localhost:{server.Port}/");

        resp.StatusCode.Should().Be(HttpStatusCode.OK,
            "the pinned self-signed cert is trusted, so the real TLS handshake succeeds and the request completes");
        (await resp.Content.ReadAsStringAsync()).Should().Be("OK");
    }

    [Fact]
    public async Task Pinned_host_rejects_when_thumbprint_does_not_match()
    {
        await using var server = new TlsServer(SelfSignedServerCert());
        using var wrongCert = SelfSignedServerCert();
        var pins = new Dictionary<string, PluginTrustedCertificate>
        {
            ["localhost"] = new() { Sha256Thumbprints = [Sha256Hex(wrongCert)] },
        };
        using var client = ClientWithPins(GuardAllowingLoopback(), pins);

        var act = async () => await client.GetAsync($"https://localhost:{server.Port}/");

        await act.Should().ThrowAsync<HttpRequestException>(
            "a server cert that does not match the pin must fail the TLS handshake");
    }
}
