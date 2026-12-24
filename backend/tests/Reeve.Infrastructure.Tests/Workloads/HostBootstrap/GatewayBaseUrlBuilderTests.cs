using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class GatewayBaseUrlBuilderTests
{
    private static GatewayBaseUrlBuilder Builder(string? podNamespace, GatewayEndpointOptions? options = null)
        => new(Options.Create(options ?? new GatewayEndpointOptions()), () => podNamespace);

    [Fact]
    public void The_pod_namespace_beats_the_settings_namespace()
        => Builder("pod-ns").BaseUrlFor(KubernetesProvider.Id, new GatewaySettingsRow(null, null, "settings-ns", null))
            .Should().Be("ws://reeve-backend.pod-ns.svc.cluster.local");

    [Fact]
    public void BackendNamespace_beats_the_pod_namespace()
        => Builder("pod-ns", new GatewayEndpointOptions { BackendNamespace = "configured" })
            .BaseUrlFor(KubernetesProvider.Id, GatewaySettingsRow.Empty)
            .Should().Be("ws://reeve-backend.configured.svc.cluster.local");

    [Fact]
    public void A_blank_BackendNamespace_hides_the_pod_namespace_as_in_the_reference()
        => Builder("pod-ns", new GatewayEndpointOptions { BackendNamespace = " " })
            .BaseUrlFor(KubernetesProvider.Id, new GatewaySettingsRow(null, null, "settings-ns", null))
            .Should().Be("ws://reeve-backend.settings-ns.svc.cluster.local");

    [Fact]
    public void A_blank_pod_namespace_falls_through()
        => Builder("  ").BaseUrlFor(KubernetesProvider.Id, GatewaySettingsRow.Empty)
            .Should().Be("ws://reeve-backend.reeve.svc.cluster.local");

    [Fact]
    public void An_override_beats_every_namespace()
        => Builder("pod-ns").BaseUrlFor(KubernetesProvider.Id, new GatewaySettingsRow(null, " ws://k ", "settings-ns", null))
            .Should().Be("ws://k");

    [Fact]
    public void An_unknown_provider_has_no_base()
        => Builder(null).BaseUrlFor(WorkloadProviderId.Parse("nomad"), GatewaySettingsRow.Empty).Should().BeNull();

    [Theory]
    [InlineData(true, 9080, "ws://127.0.0.1:9080")]
    [InlineData(false, 9080, "ws://reeve-backend:8080")]
    [InlineData(true, null, "ws://reeve-backend:8080")]
    public void A_Docker_workload_on_the_host_network_dials_the_published_port(
        bool hostNetwork, int? publishedPort, string expected)
        => Builder(null, new GatewayEndpointOptions { BackendPublishedPort = publishedPort })
            .BaseUrlFor(DockerProvider.Id, GatewaySettingsRow.Empty, hostNetwork)
            .Should().Be(expected);

    [Theory]
    [InlineData("ws://docker", null, "ws://docker")]
    [InlineData(null, "wss://external", "wss://external")]
    public void A_stored_gateway_url_beats_the_published_port(string? docker, string? external, string expected)
        => Builder(null, new GatewayEndpointOptions { BackendPublishedPort = 9080 })
            .BaseUrlFor(DockerProvider.Id, new GatewaySettingsRow(docker, null, null, external), hostNetwork: true)
            .Should().Be(expected);

    [Fact]
    public void Kubernetes_ignores_the_published_port()
        => Builder("pod-ns", new GatewayEndpointOptions { BackendPublishedPort = 9080 })
            .BaseUrlFor(KubernetesProvider.Id, GatewaySettingsRow.Empty, hostNetwork: true)
            .Should().Be("ws://reeve-backend.pod-ns.svc.cluster.local");

    [Fact]
    public void Docker_and_Manual_ignore_the_pod_namespace()
    {
        var builder = Builder("pod-ns");
        builder.BaseUrlFor(DockerProvider.Id, GatewaySettingsRow.Empty).Should().Be("ws://reeve-backend:8080");
        builder.BaseUrlFor(ManualProvider.Id, GatewaySettingsRow.Empty).Should().BeNull();
    }
}
