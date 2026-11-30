using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Microsoft.Extensions.Options;
using Amazon.S3.Model;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class HostTlsWiringTests
{
    private static HostTlsTrust Listing(TestCa ca) => HostTlsTrust.FromRoots(ca.AsCollection());

    private static async Task<bool> ReachesAsync(HttpClient client, LoopbackTlsServer server)
    {
        try
        {
            using var response = await client.GetAsync($"https://localhost:{server.Port}/");
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    private static SsrfGuard Guard(IHostTlsTrust trust, CertificateRejectionAlertReporter? reporter = null)
        => new(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance,
            hostTlsTrust: trust, tlsRejections: reporter ?? CertificateRejectionAlertReporter.None,
            allowlistProvider: TestEgressAllowlistProvider.FromOptions(new TestAllowlist { AllowedPrivateHosts = { "localhost" } }));

    private static HttpClient Guarded(SsrfGuard guard, IReadOnlyDictionary<string, PluginTrustedCertificate>? pins = null)
        => new(guard.CreateGuardedHandler(
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), allowAutoRedirect: false, trustedCertificates: pins));

    [Fact]
    public async Task A_guarded_handler_reaches_the_server_only_when_its_ca_is_listed()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);

        using var listed = Guarded(Guard(Listing(ca)));
        using var empty = Guarded(Guard(HostTlsTrust.None));

        (await ReachesAsync(listed, server)).Should().BeTrue();
        (await ReachesAsync(empty, server)).Should().BeFalse();
    }

    [Fact]
    public async Task A_pinned_host_still_accepts_only_its_pin_when_the_ca_is_listed()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        using var otherLeaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        var guard = Guard(Listing(ca));

        IReadOnlyDictionary<string, PluginTrustedCertificate> Pin(X509Certificate2 pinned) => new Dictionary<string, PluginTrustedCertificate>
        {
            ["localhost"] = new() { Sha256Thumbprints = [Convert.ToHexString(SHA256.HashData(pinned.RawData))] },
        };

        using var rightPin = Guarded(guard, Pin(leaf));
        using var wrongPin = Guarded(guard, Pin(otherLeaf));

        (await ReachesAsync(rightPin, server)).Should().BeTrue();
        (await ReachesAsync(wrongPin, server)).Should().BeFalse("a listed CA must not rescue a leaf that is not the pin");
    }

    private static DefaultSubFacadeWiring PluginWiring(IHostTlsTrust trust)
    {
        var scopeFactory = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var ssrfOptions = Options.Create(new SsrfGuardOptions());
        return new DefaultSubFacadeWiring(
            scopeFactory,
            Substitute.For<IConnectionMultiplexer>(),
            Substitute.For<IReplicaIdentity>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            new SsrfGuard(ssrfOptions, NullLogger<SsrfGuard>.Instance, hostTlsTrust: trust, tlsRejections: CertificateRejectionAlertReporter.None,
                allowlistProvider: TestEgressAllowlistProvider.FromOptions(new TestAllowlist
                {
                    AllowedAddresses = { System.Net.IPAddress.Loopback, System.Net.IPAddress.IPv6Loopback },
                })),
            ssrfOptions,
            trust,
            NullLoggerFactory.Instance,
            Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            Reeve.Infrastructure.Workloads.Gateway.Observation.NoWorkloadObservationViews.Instance,
            new Reeve.Infrastructure.Security.OpenEgressAlerts(),
            Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.PluginEgressOptions()));
    }

    private static IReadOnlyDictionary<Type, object> PluginBag(IHostTlsTrust trust) => PluginWiring(trust).Wire(
        [PluginPermissions.HttpOutbound, PluginPermissions.MqttOutbound], PluginDeviceTypeScope.AllTypes, PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["localhost"])),
        new PluginHostServicesContext(PluginHostServicesFlow.SteadyState, Guid.NewGuid(), RepositoryId: Guid.NewGuid(), PluginTypeId: "p.type",
            Requested: PluginManifestPermissions.Empty, SystemUserId: Guid.NewGuid(), Logger: NullLogger.Instance));

    [Fact]
    public async Task A_plugin_http_egress_client_reaches_the_server_only_when_the_ca_is_listed()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);

        using var listed = ((IHttpEgress)PluginBag(Listing(ca))[typeof(IHttpEgress)]).CreateHttpClient();
        using var empty = ((IHttpEgress)PluginBag(HostTlsTrust.None)[typeof(IHttpEgress)]).CreateHttpClient();

        (await ReachesAsync(listed, server)).Should().BeTrue();
        (await ReachesAsync(empty, server)).Should().BeFalse();
    }

    [Fact]
    public async Task A_plugin_http_egress_client_with_a_pin_still_accepts_only_the_pin()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        var egress = (IHttpEgress)PluginBag(Listing(ca))[typeof(IHttpEgress)];
        using var otherLeaf = ca.IssueServer();
        PluginHttpClientOptions Pinned(X509Certificate2 pin) => new()
        {
            TrustedCertificates = new Dictionary<string, PluginTrustedCertificate>
            {
                ["localhost"] = new() { Sha256Thumbprints = [Convert.ToHexString(SHA256.HashData(pin.RawData))] },
            },
        };

        using var right = egress.CreateHttpClient(Pinned(leaf));
        using var wrong = egress.CreateHttpClient(Pinned(otherLeaf));

        (await ReachesAsync(right, server)).Should().BeTrue();
        (await ReachesAsync(wrong, server)).Should().BeFalse();
    }

    [Fact]
    public void A_plugin_is_handed_the_host_trust_without_any_permission()
    {
        var trust = HostTlsTrust.None;
        var bag = PluginWiring(trust).Wire(
            [], PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll,
            new PluginHostServicesContext(PluginHostServicesFlow.SteadyState, Guid.NewGuid(), RepositoryId: Guid.NewGuid(), PluginTypeId: "p.type",
                Requested: PluginManifestPermissions.Empty, SystemUserId: Guid.NewGuid(), Logger: NullLogger.Instance));

        bag.Should().ContainKey(typeof(IHostTlsTrust)).WhoseValue.Should().BeSameAs(trust);
    }

    private static ServiceProvider FactoryClients(TestCa? listed, Action<IServiceCollection> clients)
    {
        var values = new Dictionary<string, string?>();
        if (listed is not null)
        {
            values["Tls:TrustedCaCertificates"] = listed.Pem;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHostTlsTrust(configuration);
        clients(services);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task A_factory_client_without_its_own_callback_trusts_the_listed_ca()
    {
        const string name = "plain-client";
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        using var withList = FactoryClients(ca, services => services.AddHttpClient(name));
        using var withoutList = FactoryClients(null, services => services.AddHttpClient(name));

        (await ReachesAsync(withList.GetRequiredService<IHttpClientFactory>().CreateClient(name), server)).Should().BeTrue();
        (await ReachesAsync(withoutList.GetRequiredService<IHttpClientFactory>().CreateClient(name), server)).Should().BeFalse();
    }

    [Fact]
    public async Task A_factory_client_on_the_classic_handler_trusts_the_listed_ca()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        using var provider = FactoryClients(ca, services => services.AddHttpClient("classic").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler()));

        (await ReachesAsync(provider.GetRequiredService<IHttpClientFactory>().CreateClient("classic"), server)).Should().BeTrue();
    }

    [Fact]
    public async Task A_factory_client_keeps_its_own_validation_callback()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        using var strangerCa = new TestCa("Stranger");
        using var strangerLeaf = strangerCa.IssueServer();
        await using var listedServer = new LoopbackTlsServer(leaf);
        await using var strangerServer = new LoopbackTlsServer(strangerLeaf);
        using var provider = FactoryClients(ca, services =>
        {
            services.AddHttpClient("refuses-all").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => false },
            });
            services.AddHttpClient("accepts-all").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
            });
        });
        var factory = provider.GetRequiredService<IHttpClientFactory>();

        (await ReachesAsync(factory.CreateClient("refuses-all"), listedServer)).Should().BeFalse("its own callback refuses, listed CA or not");
        (await ReachesAsync(factory.CreateClient("accepts-all"), strangerServer)).Should().BeTrue("its own callback accepts, the list does not narrow it");
    }

    internal static async Task<bool> S3ReachesAsync(IS3ClientFactory factory, LoopbackTlsServer server)
    {
        using var client = factory.Create(new S3ConnectionConfig(
            $"https://localhost:{server.Port}", "us-east-1", "bucket", "access", "secret", string.Empty, ForcePathStyle: true));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var call = client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = "bucket", Key = "key" }, cancellation.Token);
        var reached = await server.WaitForOutcomeAsync(TimeSpan.FromSeconds(20));
        await cancellation.CancelAsync();
        try
        {
            await call;
        }
        catch (Exception)
        {
        }

        return reached;
    }

    [Fact]
    public async Task An_s3_client_from_the_real_factory_reaches_the_server_only_when_the_ca_is_listed()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var listedServer = new LoopbackTlsServer(leaf);
        await using var emptyServer = new LoopbackTlsServer(leaf);

        (await S3ReachesAsync(new DefaultS3ClientFactory(Listing(ca)), listedServer)).Should().BeTrue();
        (await S3ReachesAsync(new DefaultS3ClientFactory(HostTlsTrust.None), emptyServer)).Should().BeFalse();
    }

    [Fact]
    public async Task A_factory_client_that_pins_its_own_trust_anchor_is_not_widened_to_the_list()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        using var pinnedCa = new TestCa("Pinned");
        await using var server = new LoopbackTlsServer(leaf);
        using var provider = FactoryClients(ca, services => services.AddHttpClient("pinned").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            SslOptions =
            {
                CertificateChainPolicy = new X509ChainPolicy
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    RevocationMode = X509RevocationMode.NoCheck,
                    CustomTrustStore = { pinnedCa.AsCollection()[0] },
                },
            },
        }));

        (await ReachesAsync(provider.GetRequiredService<IHttpClientFactory>().CreateClient("pinned"), server))
            .Should().BeFalse("the client's own trust anchor does not include the leaf's CA, and the list must not widen it");
    }

    private static IConfiguration VaultConfiguration(int port, TestCa? hostList, TestCa? providerBundle)
    {
        var values = new Dictionary<string, string?>
        {
            ["SecretProviders:0:Id"] = "primary",
            ["SecretProviders:0:Type"] = "vault",
            ["SecretProviders:0:Parameters:Address"] = $"https://localhost:{port}",
            ["SecretProviders:0:Parameters:KvMount"] = "secret",
            ["SecretProviders:0:Parameters:AllowedPrefixes:0"] = "home",
            ["SecretProviders:0:Parameters:Auth:Method"] = "token",
            ["SecretProviders:0:Parameters:Auth:Token:File"] = "/run/secrets/vault-token",
        };
        if (hostList is not null)
        {
            values["Tls:TrustedCaCertificates"] = hostList.Pem;
        }

        if (providerBundle is not null)
        {
            values["SecretProviders:0:Parameters:CaBundle"] = providerBundle.Pem;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public async Task A_secret_provider_trusts_the_host_list_and_its_own_ca_bundle_but_nothing_else()
    {
        using var hostCa = new TestCa("Host");
        using var bundleCa = new TestCa("Provider bundle");
        using var strangerCa = new TestCa("Stranger");
        using var hostLeaf = hostCa.IssueServer();
        using var bundleLeaf = bundleCa.IssueServer();
        using var strangerLeaf = strangerCa.IssueServer();
        await using var hostServer = new LoopbackTlsServer(hostLeaf);
        await using var bundleServer = new LoopbackTlsServer(bundleLeaf);
        await using var strangerServer = new LoopbackTlsServer(strangerLeaf);
        using var provider = ServiceCollectionExtensions.CreateStartupSecretReferenceServiceProvider(
            VaultConfiguration(hostServer.Port, hostCa, bundleCa));
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("secret-provider:primary");

        (await ReachesAsync(client, hostServer)).Should().BeTrue("the host list applies to a secret provider");
        (await ReachesAsync(client, bundleServer)).Should().BeTrue("the provider's own bundle still applies");
        (await ReachesAsync(client, strangerServer)).Should().BeFalse();
    }

    [Fact]
    public async Task A_gateway_upgrade_probe_reaches_a_gateway_only_when_its_ca_is_listed()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);
        var gateway = new Uri($"wss://localhost:{server.Port}/");
        var listed = new ClientWebSocketGatewayUpgradeProbe(NullLogger<ClientWebSocketGatewayUpgradeProbe>.Instance, Listing(ca));
        var empty = new ClientWebSocketGatewayUpgradeProbe(NullLogger<ClientWebSocketGatewayUpgradeProbe>.Instance, HostTlsTrust.None);

        (await listed.TryUpgradeAsync(gateway, CancellationToken.None)).Reachable.Should().BeTrue();
        (await empty.TryUpgradeAsync(gateway, CancellationToken.None)).Reachable.Should().BeFalse();
    }

    private static async Task<bool> MqttReachesAsync(LoopbackTlsServer server, string? caFilePath, IHostTlsTrust trust)
    {
        await using var connection = new MqttConnection(
            new MqttConnectionOptions(Role: "tls-test", UseTls: true, Host: "localhost", Port: server.Port, CaFilePath: caFilePath),
            "replica", Guid.NewGuid(), NullLogger.Instance, hostTlsTrust: trust,
            availabilityLeaderProvider: Reeve.Infrastructure.Tests.Plugins.Mqtt.SoleLeader.Provider());
        await connection.ConnectAsync(CancellationToken.None);
        return await server.WaitForOutcomeAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task A_plugin_mqtt_connection_from_the_facade_trusts_the_listed_ca_only()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var listedServer = new LoopbackTlsServer(leaf);
        await using var emptyServer = new LoopbackTlsServer(leaf);
        var tls = (Func<LoopbackTlsServer, MqttConnectionOptions>)(server =>
            new MqttConnectionOptions(Role: "tls-test", UseTls: true, Host: "localhost", Port: server.Port));

        await using (var listed = ((IMqttEgress)PluginBag(Listing(ca))[typeof(IMqttEgress)]).CreateMqttConnection(tls(listedServer)))
        {
            await listed.ConnectAsync(CancellationToken.None);
            (await listedServer.WaitForOutcomeAsync(TimeSpan.FromSeconds(20))).Should().BeTrue();
        }

        await using var empty = ((IMqttEgress)PluginBag(HostTlsTrust.None)[typeof(IMqttEgress)]).CreateMqttConnection(tls(emptyServer));
        await empty.ConnectAsync(CancellationToken.None);
        (await emptyServer.WaitForOutcomeAsync(TimeSpan.FromSeconds(20))).Should().BeFalse();
    }

    [Fact]
    public async Task An_mqtt_connection_without_a_ca_file_trusts_the_listed_ca_only()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var listedServer = new LoopbackTlsServer(leaf);
        await using var emptyServer = new LoopbackTlsServer(leaf);

        (await MqttReachesAsync(listedServer, null, Listing(ca))).Should().BeTrue();
        (await MqttReachesAsync(emptyServer, null, HostTlsTrust.None)).Should().BeFalse();
    }

    [Fact]
    public async Task An_mqtt_connection_with_a_ca_file_does_not_widen_to_the_list()
    {
        using var signer = new TestCa("Signer");
        using var other = new TestCa("Other");
        using var leaf = signer.IssueServer();
        var otherFile = Path.GetTempFileName();
        var signerFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(otherFile, other.Pem);
            await File.WriteAllTextAsync(signerFile, signer.Pem);
            await using var pinnedElsewhere = new LoopbackTlsServer(leaf);
            await using var pinnedToSigner = new LoopbackTlsServer(leaf);

            (await MqttReachesAsync(pinnedElsewhere, otherFile, Listing(signer))).Should().BeFalse();
            (await MqttReachesAsync(pinnedToSigner, signerFile, HostTlsTrust.None)).Should().BeTrue();
        }
        finally
        {
            File.Delete(otherFile);
            File.Delete(signerFile);
        }
    }

    [Theory]
    [InlineData("other.example", false)]
    [InlineData("localhost", true)]
    public async Task An_mqtt_connection_with_a_ca_file_refuses_a_certificate_of_that_ca_for_another_host_or_usage(
        string dnsName, bool clientAuthOnly)
    {
        using var signer = new TestCa("Signer");
        using var leaf = signer.IssueServer(dnsName, clientAuthOnly: clientAuthOnly);
        var signerFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(signerFile, signer.Pem);
            await using var impostor = new LoopbackTlsServer(leaf);
            using var genuineLeaf = signer.IssueServer();
            await using var genuine = new LoopbackTlsServer(genuineLeaf);

            (await MqttReachesAsync(impostor, signerFile, HostTlsTrust.None)).Should().BeFalse();
            (await MqttReachesAsync(genuine, signerFile, HostTlsTrust.None)).Should().BeTrue();
        }
        finally
        {
            File.Delete(signerFile);
        }
    }
}
