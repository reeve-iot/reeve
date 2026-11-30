using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Amazon.S3;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class TlsResumptionTests
{
    public static TheoryData<string> Clients => ["factory", "guarded", "guarded-pinned", "s3", "gateway-probe", "secret-provider"];

    [Theory]
    [MemberData(nameof(Clients))]
    public async Task A_new_connection_does_not_offer_a_session_the_client_cached(string client)
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        var trust = HostTlsTrust.FromRoots(ca.AsCollection());
        using var provider = Services(trust);
        using var secretProvider = client == "secret-provider" ? SecretProvider(ca, server.Port) : null;
        var send = client == "secret-provider"
            ? port => Get(secretProvider!.GetRequiredService<IHttpClientFactory>().CreateClient("secret-provider:primary"), port)
            : Sender(client, provider, trust, leaf);

        await send(server.Port);
        await send(server.Port);
        await send(server.Port);

        server.Requests.Should().Be(3, "every connection completed its handshake");
        server.ResumptionOffers.Should().Be(0, "each connection starts a full handshake");
    }

    [Fact]
    public async Task A_client_that_may_resume_offers_its_cached_session_so_the_observation_can_fail()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);

        for (var i = 0; i < 3; i++)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
            await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost", AllowTlsResume = true });
            await ssl.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n"));
            (await ssl.ReadAsync(new byte[1024])).Should().BeGreaterThan(0);
        }

        server.ResumptionOffers.Should().BeGreaterThan(0, "the ClientHello of a client allowed to resume carries the cached session");
    }

    private static ServiceProvider SecretProvider(TestCa ca, int port) =>
        ServiceCollectionExtensions.CreateStartupSecretReferenceServiceProvider(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SecretProviders:0:Id"] = "primary",
                ["SecretProviders:0:Type"] = "vault",
                ["SecretProviders:0:Parameters:Address"] = $"https://localhost:{port}",
                ["SecretProviders:0:Parameters:KvMount"] = "secret",
                ["SecretProviders:0:Parameters:CaBundle"] = ca.Pem,
                ["SecretProviders:0:Parameters:AllowedPrefixes:0"] = "home",
                ["SecretProviders:0:Parameters:Auth:Method"] = "token",
                ["SecretProviders:0:Parameters:Auth:Token:File"] = "/run/secrets/vault-token",
            }).Build(), _ => { });

    private static ServiceProvider Services(IHostTlsTrust trust)
    {
        var services = new ServiceCollection();
        services.AddSingleton(trust);
        services.AddSingleton(CertificateRejectionAlertReporter.None);
        services.AddSingleton<IHttpMessageHandlerBuilderFilter, HostTlsHandlerBuilderFilter>();
        services.AddHttpClient("probe");
        return services.BuildServiceProvider();
    }

    private static Func<int, Task> Sender(string client, ServiceProvider provider, IHostTlsTrust trust, X509Certificate2 leaf)
    {
        var guard = new SsrfGuard(
            Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
            trust, CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(new TestAllowlist { AllowedPrivateHosts = { "localhost" } }));
        var pins = new Dictionary<string, PluginTrustedCertificate>
        {
            ["localhost"] = new() { Sha256Thumbprints = [Convert.ToHexString(SHA256.HashData(leaf.RawData))] },
        };
        HttpClient Guarded(IReadOnlyDictionary<string, PluginTrustedCertificate>? trusted) => new(guard.CreateGuardedHandler(
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), allowAutoRedirect: false, trustedCertificates: trusted));

        return client switch
        {
            "factory" => port => Get(provider.GetRequiredService<IHttpClientFactory>().CreateClient("probe"), port),
            "guarded" => port => Get(Guarded(null), port),
            "guarded-pinned" => port => Get(Guarded(pins), port),
            "s3" => port => Get(new HostTlsS3HttpClientFactory(trust).CreateHttpClient(new AmazonS3Config()), port),
            _ => async port => await new ClientWebSocketGatewayUpgradeProbe(NullLogger<ClientWebSocketGatewayUpgradeProbe>.Instance, trust)
                .TryUpgradeAsync(new Uri($"wss://localhost:{port}/"), CancellationToken.None),
        };
    }

    private static async Task Get(HttpClient client, int port)
    {
        using (client)
        {
            try
            {
                using var response = await client.GetAsync($"https://localhost:{port}/");
                await response.Content.ReadAsStringAsync();
            }
            catch (HttpRequestException)
            {
            }
        }
    }
}
