using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class WorkloadSessionDiagnosticsCurlProbeTests
{
    private static readonly Guid Instance = new("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    [Fact]
    public void Generates_the_expected_golden_upgrade_probe_command()
    {
        var probe = WorkloadSessionDiagnosticsCurlProbe.Build("https://reeve.example.com", Instance);

        probe.Should().Be(
            "curl --include \\\n" +
            "  --header \"Connection: Upgrade\" \\\n" +
            "  --header \"Upgrade: websocket\" \\\n" +
            "  --header \"Sec-WebSocket-Version: 13\" \\\n" +
            "  --header \"Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\" \\\n" +
            "  --header \"Authorization: Bearer <REEVE_WORKLOAD_TOKEN>\" \\\n" +
            "  \"https://reeve.example.com/ws/workloads/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee\"");
    }

    [Fact]
    public void Never_embeds_a_real_token_only_the_placeholder()
    {
        var probe = WorkloadSessionDiagnosticsCurlProbe.Build("https://reeve.example.com", Instance);

        probe.Should().Contain("<REEVE_WORKLOAD_TOKEN>");
        probe.Should().NotContain("rwt_", "the probe must never carry a real token — reveal is a separate concern");
    }

    [Fact]
    public void Trims_a_trailing_slash_on_the_base_url_so_the_path_is_not_doubled()
    {
        var probe = WorkloadSessionDiagnosticsCurlProbe.Build("https://reeve.example.com/", Instance);

        probe.Should().Contain("\"https://reeve.example.com/ws/workloads/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee\"");
        probe.Should().NotContain("//ws/workloads");
    }

    [Fact]
    public void A_wss_base_url_is_probed_over_https_since_curl_cannot_speak_wss()
    {
        var probe = WorkloadSessionDiagnosticsCurlProbe.Build("wss://reeve.example.com", Instance);

        probe.Should().Contain("\"https://reeve.example.com/ws/workloads/", "a wss:// base maps to an https:// upgrade dry-run");
    }

    [Fact]
    public void A_blank_base_url_falls_back_to_a_documented_placeholder_host()
    {
        var probe = WorkloadSessionDiagnosticsCurlProbe.Build("   ", Instance);

        probe.Should().Contain("<EXTERNAL_GATEWAY_URL>", "with no configured externalGatewayUrl the command shows a placeholder to fill in");
    }
}
