using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions.Providers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class DockerGatewayPreflightChecksTests
{
    [Fact]
    public void An_unparseable_url_is_the_reference_error_and_no_pass()
        => DockerGatewayPreflightChecks.For("reeve-backend:8080", hostNetwork: false).Should().Equal(PreflightCheck.Fail(
            "docker-gateway-url",
            PreflightSeverity.Error,
            "The resolved workload gateway URL 'reeve-backend:8080' could not be parsed into a host:port to probe.",
            fixSnippet: "Set docker.gatewayUrl to a valid ws(s)://host[:port] gateway base URL, then re-run preflight."));

    [Fact]
    public void Port_zero_is_the_unparseable_error()
        => DockerGatewayPreflightChecks.For("ws://reeve-backend:0", hostNetwork: false).Should().ContainSingle()
            .Which.Message.Should().Be(
                "The resolved workload gateway URL 'ws://reeve-backend:0' could not be parsed into a host:port to probe.");

    [Fact]
    public void A_non_websocket_scheme_is_the_reference_error_and_no_pass()
        => DockerGatewayPreflightChecks.For("http://reeve-backend:8080", hostNetwork: false).Should().Equal(PreflightCheck.Fail(
            "docker-gateway-url",
            PreflightSeverity.Error,
            "The resolved workload gateway URL 'http://reeve-backend:8080' uses the 'http://' scheme. The gateway is a "
                + "WEBSOCKET endpoint, so the sidecar cannot connect to it — and because the host and port are "
                + "usually correct, a reachability probe passes while the workload never leaves "
                + "PendingConfiguration.",
            fixSnippet: "Use 'ws://' (or 'wss://' with TLS) instead of 'http://' — the host, port and "
                + "path stay the same."));

    [Fact]
    public void The_gates_name_the_url_trimmed_as_the_reference_resolves_it()
        => DockerGatewayPreflightChecks.For("  http://reeve-backend:8080 ", hostNetwork: false).Should().ContainSingle()
            .Which.Message.Should().StartWith("The resolved workload gateway URL 'http://reeve-backend:8080' uses");

    [Fact]
    public void Loopback_on_a_host_network_sidecar_is_the_reference_info_pass_and_no_loopback_warning()
        => DockerGatewayPreflightChecks.For("ws://127.0.0.1:8080", hostNetwork: true).Should().Equal(PreflightCheck.Pass(
            "docker-gateway-reachable",
            "The workload session gateway (127.0.0.1:8080) is reachable from this hostNetwork sidecar — it shares the "
                + "host's network namespace, so a loopback/host-local gateway (127.0.0.1 / localhost / ::1 / 0.0.0.0) "
                + "is dialable directly. The shared-bridge reachability probe is skipped because it runs from a "
                + "different (bridge) vantage that cannot reach the host loopback and would false-fail.",
            PreflightSeverity.Info));

    [Fact]
    public void Loopback_with_a_default_port_names_the_scheme_default()
        => DockerGatewayPreflightChecks.For("wss://localhost", hostNetwork: true).Should().ContainSingle()
            .Which.Message.Should().StartWith("The workload session gateway (localhost:443) is reachable");

    [Fact]
    public void Loopback_on_the_bridge_is_the_url_check_s_warning_and_nothing_else()
        => DockerGatewayPreflightChecks.For("ws://127.0.0.1:8080", hostNetwork: false)
            .Should().Equal(DockerGatewayUrlChecks.For("ws://127.0.0.1:8080"));

    [Fact]
    public void Loopback_under_a_wrong_scheme_on_host_network_is_the_scheme_error_only()
        => DockerGatewayPreflightChecks.For("http://localhost:8080", hostNetwork: true).Should().ContainSingle()
            .Which.Should().Match<PreflightCheck>(c => c.Id == "docker-gateway-url" && !c.Passed && c.Severity == PreflightSeverity.Error);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_well_formed_routable_url_is_the_url_pass_and_no_reachability_row(bool hostNetwork)
        => DockerGatewayPreflightChecks.For("ws://reeve-backend:8080", hostNetwork)
            .Should().Equal(DockerGatewayUrlChecks.For("ws://reeve-backend:8080"));

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void No_url_is_the_url_check_s_error_alone(string? url)
        => DockerGatewayPreflightChecks.For(url, hostNetwork: false).Should().Equal(DockerGatewayUrlChecks.For(url));
}
