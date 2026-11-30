using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions.Providers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class DockerGatewayUrlChecksTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void No_url_is_a_blocking_error(string? url)
        => DockerGatewayUrlChecks.For(url).Should().Be(PreflightCheck.Fail(
            "docker-gateway-url",
            PreflightSeverity.Error,
            "No workload gateway URL is configured — docker.gatewayUrl and manual.externalGatewayUrl are both "
                + "unset, so a docker-hosted sidecar has no backend session gateway to dial.",
            fixSnippet: "Set docker.gatewayUrl (or manual.externalGatewayUrl) to the backend's externally-reachable "
                + "ws(s):// gateway base URL, then re-run preflight."));

    [Fact]
    public void A_loopback_url_warns_with_the_fix()
        => DockerGatewayUrlChecks.For("ws://127.0.0.1:8080").Should().Be(PreflightCheck.Fail(
            "docker-gateway-url-loopback",
            PreflightSeverity.Warning,
            "The resolved workload gateway URL 'ws://127.0.0.1:8080' points at a loopback/wildcard host "
                + "(localhost / 127.0.0.0/8 / ::1 / 0.0.0.0), which is bound to the backend host only and is "
                + "invisible from inside the shared container network — a docker-hosted sidecar would run but "
                + "never reach Healthy.",
            fixSnippet: "Point docker.gatewayUrl at an address reachable from inside the shared workload network "
                + "(a routable host/IP or host.docker.internal — not 127.0.0.1/localhost), then re-run preflight."));

    [Fact]
    public void A_routable_url_passes()
        => DockerGatewayUrlChecks.For("ws://reeve-backend:8080").Should().Be(PreflightCheck.Pass(
            "docker-gateway-url",
            "The workload gateway URL resolves to 'ws://reeve-backend:8080'."));
}
