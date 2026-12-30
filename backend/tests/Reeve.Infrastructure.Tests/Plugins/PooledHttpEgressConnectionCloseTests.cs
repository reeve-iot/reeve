using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Security;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PooledHttpEgressConnectionCloseTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_request_that_asks_to_close_its_connection_neither_takes_nor_leaves_a_pooled_one(bool pinned)
    {
        await using var server = new KeepOpenServer();
        using var client = VendedClient(pinned ? Pinned() : null);
        var url = $"http://127.0.0.1:{server.Port}/control";

        await SendAsync(client, url, close: false);
        await SendAsync(client, url, close: true);
        await SendAsync(client, url, close: true);
        await SendAsync(client, url, close: false);

        var connections = server.ConnectionOfEachRequest;
        connections.Should().HaveCount(4);
        connections.Take(3).Should().OnlyHaveUniqueItems("a closing request neither takes nor leaves a pooled connection");
        connections[3].Should().Be(connections[0], "a request without the header reuses the pooled connection");
    }

    [Fact]
    public async Task A_camera_origin_header_that_asks_to_close_gets_a_connection_of_its_own()
    {
        await using var server = new KeepOpenServer();
        var services = new ServiceCollection().AddLogging();
        services.AddCameraProxyClient();
        await using var provider = services.BuildServiceProvider();
        var camera = provider.GetRequiredService<CameraProxyClient>();
        var headers = new Dictionary<string, string> { ["Connection"] = "close" };
        var uri = new Uri($"http://127.0.0.1:{server.Port}/snapshot");

        using (await camera.OpenAsync(uri, headers, TestContext.Current.CancellationToken))
        {
        }

        using (await camera.OpenAsync(uri, headers, TestContext.Current.CancellationToken))
        {
        }

        server.ConnectionOfEachRequest.Should().OnlyHaveUniqueItems().And.HaveCount(2);
    }

    private static PluginHttpClientOptions Pinned() => new()
    {
        TrustedCertificates = new Dictionary<string, PluginTrustedCertificate>
        {
            ["other.test"] = new() { Sha256Thumbprints = [new string('a', 64)] },
        },
    };

    private static async Task SendAsync(HttpClient client, string url, bool close)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.ConnectionClose = close ? true : null;
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }

    private static HttpClient VendedClient(PluginHttpClientOptions? options)
    {
        var sp = new ServiceCollection().AddSingleton(Substitute.For<IPluginInstanceManager>()).BuildServiceProvider();
        var ssrfOptions = Options.Create(new SsrfGuardOptions());
        var wiring = new DefaultSubFacadeWiring(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new FakeDeviceView().Index,
            new SsrfGuard(ssrfOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
                allowlistProvider: TestEgressAllowlistProvider.FromOptions(new TestAllowlist { AllowedAddresses = { IPAddress.Loopback } })),
            ssrfOptions, HostTlsTrust.None,
            NullLoggerFactory.Instance,
            Substitute.For<IWorkloadSessionRegistry>(),
            new OpenEgressAlerts(),
            Options.Create(new PluginEgressOptions()),
            Substitute.For<Reeve.Application.Generations.IConfigView<Reeve.Application.Workloads.DeploymentState>>());
        var bag = wiring.Wire(
            [PluginPermissions.HttpOutbound], PluginDeviceTypeScope.AllTypes,
            PluginEgressScope.FromGrant(PluginHostScope.FromTokens([PluginHostScope.AnyHostToken])),
            new(PluginHostServicesFlow.SteadyState, Guid.NewGuid(), true, RepositoryId: Guid.NewGuid(), PluginTypeId: "acme.dlna",
                Requested: PluginManifestPermissions.Empty, SystemUserId: Guid.NewGuid(), Logger: NullLogger.Instance));
        return ((IHttpEgress)bag[typeof(IHttpEgress)]).CreateHttpClient(options);
    }
}
