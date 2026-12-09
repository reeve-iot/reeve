using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Workloads.Managed;
using Xunit;

namespace Reeve.Infrastructure.Tests.Configuration;

public sealed class ManagedBindingTests
{
    private static IConfigurationRoot Json(string json) =>
        new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();

    [Fact]
    public void The_home_section_reaches_its_options()
    {
        var configuration = Json("""{"Home":{"Name":"Casa","Latitude":50.5,"TimeZoneId":"Europe/Warsaw","Locale":"pl-PL"}}""");

        var options = ManagedHome.Binding.Bind(configuration.GetSection(ManagedHomeOptions.SectionName), new ManagedSecretBindings());

        options.Name.Should().Be("Casa");
        options.Latitude.Should().Be(50.5);
        options.TimeZoneId.Should().Be("Europe/Warsaw");
        options.Locale.Should().Be("pl-PL");
    }

    [Fact]
    public void The_egress_section_reaches_its_entries()
    {
        var configuration = Json("""{"Egress":{"Entries":[{"Kind":"Host","Pattern":"api.example.test","Note":"weather"}]}}""");

        var options = ManagedEgress.Binding.Bind(configuration.GetSection(ManagedEgressOptions.SectionName), new ManagedSecretBindings());

        options.Entries.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Kind = "Host", Pattern = "api.example.test", Note = "weather" });
    }

    [Fact]
    public void The_media_plane_section_reaches_its_switches()
    {
        var configuration = Json("""{"MediaPlane":{"WebRtc":false,"ForceTranscode":true}}""");

        var options = ManagedMediaPlane.Binding.Bind(configuration.GetSection(ManagedMediaPlaneOptions.SectionName), new ManagedSecretBindings());

        options.WebRtc.Should().BeFalse();
        options.ForceTranscode.Should().BeTrue();
        options.Fmp4.Should().BeNull();
    }

    [Fact]
    public void The_trusted_keys_section_reaches_its_lists()
    {
        var configuration = Json("""{"TrustedKeys":{"Trusted":[{"Key":"AAAA","Signer":"acme"}],"Revoked":[{"Key":"BBBB"}]}}""");

        var options = ManagedTrustedKeys.Binding.Bind(configuration.GetSection(ManagedTrustedKeysOptions.SectionName), new ManagedSecretBindings());

        options.Trusted.Should().ContainSingle().Which.Signer.Should().Be("acme");
        options.Revoked.Should().ContainSingle().Which.Key.Should().Be("BBBB");
    }

    [Fact]
    public void The_workload_providers_section_reaches_its_declarations()
    {
        var configuration = Json(
            """{"Docker":{"SocketUri":"unix:///run/docker.sock","RegistryCredentials":[{"HostPattern":"ghcr.io","Username":"bot","AuthType":"Bearer"}]},"Kubernetes":{"Namespace":"reeve","ConnectionMode":"InCluster"}}""");

        var declared = WorkloadProvidersDescriptor.Bind(configuration)!;

        declared.Docker!.SocketUri.Should().Be("unix:///run/docker.sock");
        declared.Docker.RegistryCredentials.Should().ContainSingle().Which.AuthType.Should().Be(DeclaredRegistryAuthType.Bearer);
        declared.Kubernetes!.Namespace.Should().Be("reeve");
        declared.Kubernetes.ConnectionMode.Should().Be(DeclaredKubernetesConnectionMode.InCluster);
    }

    [Fact]
    public void The_workload_orchestrator_section_reaches_its_declaration()
    {
        var configuration = Json("""{"Provider":"docker","AllowUnpinnedImages":true,"Mirrors":[{"MatchRegistry":"docker.io","MirrorRegistry":"mirror.example.test"}]}""");

        var declared = WorkloadOrchestratorDescriptor.Bind(configuration)!;

        declared.Provider.Should().Be("docker");
        declared.AllowUnpinnedImages.Should().BeTrue();
        declared.Mirrors.Should().ContainSingle().Which.MirrorRegistry.Should().Be("mirror.example.test");
    }

    [Theory]
    [InlineData("""{"Provider":{"Name":"docker"}}""", "Provider:Name")]
    [InlineData("""{"AllowUnpinnedImages":{"Value":true}}""", "AllowUnpinnedImages:Value")]
    public void A_value_nested_under_a_single_setting_is_named_as_unknown(string json, string expected)
    {
        var nested = ManagedSections.UnknownKeys(
            typeof(DeclaredWorkloadOrchestrator), Json("{\"Orchestrator\":" + json + "}").GetSection("Orchestrator"));

        nested.Should().Equal(expected);
    }

    [Fact]
    public void A_list_element_that_does_not_fit_its_setting_is_refused_instead_of_dropped()
    {
        var configuration = Json("""{"Docker":{"RegistryCredentials":[{"HostPattern":"ghcr.io","AuthType":"nope"}]}}""");

        var bind = () => WorkloadProvidersDescriptor.Bind(configuration);

        bind.Should().Throw<InvalidOperationException>();
    }
}
