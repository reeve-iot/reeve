using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.Providers;
using Orleans.Runtime;
using Orleans.Runtime.MembershipService.SiloMetadata;
using Orleans.Storage;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Files;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Grains.PoolCluster;
using Reeve.PluginHost.Protocol;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class PoolSiloCompositionTests : IDisposable
{
    private const string Fingerprint = "0123456789abcdef";

    private readonly TestAuthority authority = new();
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        authority.Dispose();
    }

    [Fact]
    public void The_silo_is_configured_for_the_cluster_of_its_pool_with_the_endpoints_the_plan_names()
    {
        using var host = Build(new PoolSiloEndpointSettings(11111, 30000, null, null, null), new PoolAdvertisementChoice.Advertised(IPAddress.Parse("10.4.0.7"), 41111, 40000));

        var cluster = host.Services.GetRequiredService<IOptions<ClusterOptions>>().Value;
        var endpoints = host.Services.GetRequiredService<IOptions<EndpointOptions>>().Value;

        cluster.ClusterId.Should().Be("pool:garage");
        cluster.ServiceId.Should().Be("pool:garage");
        endpoints.AdvertisedIPAddress.Should().Be(IPAddress.Parse("10.4.0.7"));
        endpoints.SiloPort.Should().Be(41111);
        endpoints.GatewayPort.Should().Be(40000);
        endpoints.SiloListeningEndpoint.Should().Be(new IPEndPoint(IPAddress.Any, 11111));
        endpoints.GatewayListeningEndpoint.Should().Be(new IPEndPoint(IPAddress.Any, 30000));
    }

    [Fact]
    public void Membership_and_the_default_grain_storage_go_through_the_backend()
    {
        using var host = Build(new PoolSiloEndpointSettings(11111, 30000, null, null, null), new PoolAdvertisementChoice.Advertised(IPAddress.Parse("10.4.0.7"), 11111, 30000));

        host.Services.GetRequiredService<IMembershipTable>().Should().BeOfType<HttpMembershipTable>();
        host.Services.GetRequiredKeyedService<IGrainStorage>(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME).Should().BeOfType<HttpGrainStorage>();
    }

    [Fact]
    public void The_build_of_the_pool_is_one_entry_of_the_silo_metadata()
    {
        using var host = Build(new PoolSiloEndpointSettings(11111, 30000, null, null, null), new PoolAdvertisementChoice.Advertised(IPAddress.Parse("10.4.0.7"), 11111, 30000));

        host.Services.GetRequiredService<IOptions<SiloMetadata>>().Value.Metadata
            .Should().Equal(new Dictionary<string, string> { [PoolSiloMetadata.BuildKey] = "1.2.3+build" });
    }

    [Fact]
    public void The_membership_row_of_the_silo_names_its_build_so_a_backend_client_can_read_it()
    {
        using var host = Build(new PoolSiloEndpointSettings(11111, 30000, null, null, null), new PoolAdvertisementChoice.Advertised(IPAddress.Parse("10.4.0.7"), 11111, 30000));

        var siloName = host.Services.GetRequiredService<IOptions<SiloOptions>>().Value.SiloName;

        PoolSiloName.BuildOf(siloName).Should().Be("1.2.3+build");
    }

    [Fact]
    public void A_build_longer_than_the_silo_name_can_carry_is_refused_with_a_text_for_the_operator()
    {
        var plan = new PoolSiloPlan(Identity(), new PoolBackendClient(http, new Uri("https://backend.example"), "rpt_token", _ => { }), new PoolSiloEndpointSettings(11111, 30000, null, null, null), new PoolAdvertisementChoice.Advertised(IPAddress.Parse("10.4.0.7"), 11111, 30000), new string('x', PoolSiloName.MaxBuildLength + 1));

        using var host = PoolSilo.Build(plan, NullLoggerFactory.Instance, new TaskCompletionSource());

        var resolve = () => host.Services.GetRequiredService<IOptions<SiloOptions>>().Value;

        resolve.Should().Throw<ArgumentException>().WithMessage("*shorter version*");
    }

    [Fact]
    public void A_silo_name_is_the_prefix_the_build_and_five_hex_digits_and_the_build_is_read_up_to_the_last_slash()
    {
        PoolSiloName.Of("1.2.3+a/b").Should().MatchRegex("^reeve-pool/1\\.2\\.3\\+a/b/[0-9a-f]{5}$");
        PoolSiloName.BuildOf(PoolSiloName.Of("1.2.3+a/b")).Should().Be("1.2.3+a/b");
        PoolSiloName.BuildOf("Silo_1234").Should().BeNull();
    }

    [Fact]
    public void The_silo_waits_for_the_answer_of_a_call_longer_than_the_thirty_seconds_orleans_allows_by_default()
    {
        using var host = Build(new PoolSiloEndpointSettings(11111, 30000, null, null, null), new PoolAdvertisementChoice.Advertised(IPAddress.Parse("10.4.0.7"), 11111, 30000));

        host.Services.GetRequiredService<IOptions<SiloMessagingOptions>>().Value.ResponseTimeout.Should().Be(EnvelopeTimeouts.ResponseCeiling);
        EnvelopeTimeouts.ResponseCeiling.Should().BeGreaterThan(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void A_silo_planned_without_a_files_directory_refuses_to_build_the_envelope_runtime_with_a_text_for_the_operator()
    {
        using var host = Build(new PoolSiloEndpointSettings(11111, 30000, null, null, null), new PoolAdvertisementChoice.Advertised(IPAddress.Parse("10.4.0.7"), 11111, 30000));

        var resolve = () => host.Services.GetRequiredService<PoolEnvelopeRuntime>();

        resolve.Should().Throw<InvalidOperationException>().WithMessage("*files directory*");
    }

    [Fact]
    public void A_silo_planned_with_a_files_directory_builds_the_envelope_runtime_once()
    {
        var directory = PoolFileDirectory.Resolve("garage", Path.GetTempPath());
        var plan = new PoolSiloPlan(Identity(), new PoolBackendClient(http, new Uri("https://backend.example"), "rpt_token", _ => { }), new PoolSiloEndpointSettings(11111, 30000, null, null, null), new PoolAdvertisementChoice.Advertised(IPAddress.Parse("10.4.0.7"), 11111, 30000), "1.2.3+build", directory);
        using var host = PoolSilo.Build(plan, NullLoggerFactory.Instance, new TaskCompletionSource());

        var first = host.Services.GetRequiredService<PoolEnvelopeRuntime>();

        host.Services.GetRequiredService<PoolEnvelopeRuntime>().Should().BeSameAs(first);
    }

    [Fact]
    public void A_fatal_error_of_the_silo_goes_to_the_pool_and_the_host_installs_no_console_lifetime()
    {
        using var host = Build(new PoolSiloEndpointSettings(11111, 30000, null, null, null), new PoolAdvertisementChoice.Advertised(IPAddress.Parse("10.4.0.7"), 11111, 30000));

        host.Services.GetRequiredService<IFatalErrorHandler>().Should().BeOfType<PoolSiloFatalErrorHandler>();
        host.Services.GetRequiredService<IHostLifetime>().Should().BeOfType<PoolSiloHostLifetime>();
    }

    [Fact]
    public void The_validator_of_the_silo_port_accepts_only_its_own_pool_and_the_one_of_the_gateway_port_accepts_the_backend_too()
    {
        using var own = authority.Issue(PoolCertificateSubjects.ForPool("garage"), Fingerprint);
        using var backend = authority.Issue(PoolCertificateSubjects.Backend, null);
        using var other = authority.Issue(PoolCertificateSubjects.ForPool("orchard"), Fingerprint);
        var identity = Identity();

        identity.PeerValidator().IsAccepted(own).Should().BeTrue();
        identity.PeerValidator().IsAccepted(backend).Should().BeFalse();
        identity.PeerValidator().IsAccepted(other).Should().BeFalse();
        identity.SiloValidator().IsAccepted(own).Should().BeTrue();
        identity.SiloValidator().IsAccepted(backend).Should().BeTrue();
        identity.SiloValidator().IsAccepted(other).Should().BeFalse();
    }

    private PoolIdentity Identity() => new("garage", Fingerprint, authority.Issue(PoolCertificateSubjects.ForPool("garage"), Fingerprint), authority.Certificate);

    private IHost Build(PoolSiloEndpointSettings endpoints, PoolAdvertisementChoice.Advertised advertisement)
    {
        var backend = new PoolBackendClient(http, new Uri("https://backend.example"), "rpt_token", _ => { });
        var plan = new PoolSiloPlan(Identity(), backend, endpoints, advertisement, "1.2.3+build");
        return PoolSilo.Build(plan, NullLoggerFactory.Instance, new TaskCompletionSource());
    }
}
