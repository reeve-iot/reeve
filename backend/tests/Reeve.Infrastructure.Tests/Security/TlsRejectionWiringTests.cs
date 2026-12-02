using System.Net.Http;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Egress;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class TlsRejectionWiringTests
{
    private static async Task GetAsync(HttpClient client, LoopbackTlsServer server)
    {
        try
        {
            using var response = await client.GetAsync($"https://localhost:{server.Port}/");
        }
        catch (HttpRequestException)
        {
        }
    }

    private static ServiceProvider FactoryClient(ITlsRejectionSink sink, TestCa? listed)
    {
        var values = new Dictionary<string, string?>();
        if (listed is not null) values["Tls:TrustedCaCertificates"] = listed.Pem;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(sink);
        services.AddHostTlsTrust(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddHttpClient("probe");
        services.AddHttpClient("classic").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler());
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("probe")]
    [InlineData("classic")]
    public async Task A_factory_client_reports_a_refused_certificate_under_the_host_it_dialled(string client)
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        var sink = Substitute.For<ITlsRejectionSink>();
        using var provider = FactoryClient(sink, null);

        await GetAsync(provider.GetRequiredService<IHttpClientFactory>().CreateClient(client), server);

        sink.Received(1).Report(client, "localhost", Arg.Is<TlsRejection>(rejection => rejection.Issuer.Contains("Reeve test CA", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_factory_client_reports_nothing_for_a_certificate_the_list_accepts()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        var sink = Substitute.For<ITlsRejectionSink>();
        using var provider = FactoryClient(sink, ca);

        await GetAsync(provider.GetRequiredService<IHttpClientFactory>().CreateClient("probe"), server);

        sink.DidNotReceiveWithAnyArgs().Report(default!, default!, default!);
    }

    private static SsrfGuard Guard(ITlsRejectionSink sink, TestCa? listed) => new(
        Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
        listed is null ? HostTlsTrust.None : HostTlsTrust.FromRoots(listed.AsCollection()),
        new CertificateRejectionAlertReporter(sink, NullLogger<CertificateRejectionAlertReporter>.Instance),
        allowlistProvider: TestEgressAllowlistProvider.FromOptions(new TestAllowlist { AllowedPrivateHosts = { "localhost" } }));

    private static HttpClient Guarded(SsrfGuard guard, IReadOnlyDictionary<string, PluginTrustedCertificate>? pins = null) => new(
        guard.CreateGuardedHandler(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), allowAutoRedirect: false,
            trustedCertificates: pins, tlsSubsystem: "core:test"));

    [Fact]
    public async Task A_guarded_handler_reports_a_refused_certificate_and_stays_quiet_for_a_listed_one()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var refusedServer = new LoopbackTlsServer(leaf);
        await using var acceptedServer = new LoopbackTlsServer(leaf);
        var refusing = Substitute.For<ITlsRejectionSink>();
        var accepting = Substitute.For<ITlsRejectionSink>();

        using (var client = Guarded(Guard(refusing, null))) await GetAsync(client, refusedServer);
        using (var client = Guarded(Guard(accepting, ca))) await GetAsync(client, acceptedServer);

        refusing.Received(1).Report("core:test", "localhost", Arg.Any<TlsRejection>());
        accepting.DidNotReceiveWithAnyArgs().Report(default!, default!, default!);
    }

    [Fact]
    public async Task A_guarded_handler_reports_a_leaf_that_is_not_the_pin()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        using var otherLeaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        var sink = Substitute.For<ITlsRejectionSink>();
        var pins = new Dictionary<string, PluginTrustedCertificate>
        {
            ["localhost"] = new() { Sha256Thumbprints = [Convert.ToHexString(SHA256.HashData(otherLeaf.RawData))] },
        };

        using var client = Guarded(Guard(sink, ca), pins);
        await GetAsync(client, server);

        sink.Received(1).Report("core:test", "localhost", Arg.Any<TlsRejection>());
    }

    [Fact]
    public async Task A_secret_provider_reports_a_refused_certificate_under_its_own_name()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        var sink = Substitute.For<ITlsRejectionSink>();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SecretProviders:0:Id"] = "primary",
            ["SecretProviders:0:Type"] = "vault",
            ["SecretProviders:0:Parameters:Address"] = $"https://localhost:{server.Port}",
            ["SecretProviders:0:Parameters:KvMount"] = "secret",
            ["SecretProviders:0:Parameters:AllowedPrefixes:0"] = "home",
            ["SecretProviders:0:Parameters:Auth:Method"] = "token",
            ["SecretProviders:0:Parameters:Auth:Token:File"] = "/run/secrets/vault-token",
        }).Build();
        using var provider = ServiceCollectionExtensions.CreateStartupSecretReferenceServiceProvider(
            configuration, services => services.AddSingleton(sink));

        await GetAsync(provider.GetRequiredService<IHttpClientFactory>().CreateClient("secret-provider:primary"), server);

        sink.Received(1).Report("secret-provider:primary", "localhost", Arg.Any<TlsRejection>());
    }
}
