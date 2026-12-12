using AwesomeAssertions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class DhcpMatcherTests
{
    private static DiscoveredCandidate MakeDhcpCandidate(
        string? vci = null, string? hostname = null, int[]? prl = null)
        => new(
            Type: "dhcp",
            Identifier: "hash-or-mac",
            SuggestedPluginTypeId: null,
            Metadata: new Dictionary<string, object?>
            {
                ["messageType"] = "DISCOVER",
                ["vendorClassIdentifier"] = (object?)(vci ?? ""),
                ["hostname"] = (object?)(hostname ?? ""),
                ["parameterRequestList"] = (object?)(prl?.Cast<object>().ToArray() ?? Array.Empty<object>())
            });

    [Fact]
    public void Matches_by_vendorClassIdentifier()
    {
        var criteria = new Dictionary<string, string> { ["vendorClassIdentifier"] = "android-dhcp-12" };
        var candidate = MakeDhcpCandidate(vci: "android-dhcp-12");

        DhcpMatcher.Matches(candidate, criteria).Should().BeTrue();
    }

    [Fact]
    public void Matches_returns_false_when_vci_mismatches()
    {
        var criteria = new Dictionary<string, string> { ["vendorClassIdentifier"] = "android-dhcp-12" };
        var candidate = MakeDhcpCandidate(vci: "MSFT 5.0");

        DhcpMatcher.Matches(candidate, criteria).Should().BeFalse();
    }

    [Fact]
    public void Matches_by_hostnamePattern()
    {
        var criteria = new Dictionary<string, string> { ["hostnamePattern"] = "Ring-.*" };
        var candidate = MakeDhcpCandidate(hostname: "Ring-Doorbell-Pro");

        DhcpMatcher.Matches(candidate, criteria).Should().BeTrue();
    }

    [Fact]
    public void Matches_returns_false_when_type_is_not_dhcp()
    {
        var criteria = new Dictionary<string, string> { ["hostnamePattern"] = ".*" };
        var candidate = new DiscoveredCandidate("ssdp", "id", null, new Dictionary<string, object?> { ["hostname"] = "test" });

        DhcpMatcher.Matches(candidate, criteria).Should().BeFalse();
    }

    [Fact]
    public void Matches_returns_true_with_empty_criteria()
    {
        var candidate = MakeDhcpCandidate();
        DhcpMatcher.Matches(candidate, new Dictionary<string, string>()).Should().BeTrue();
    }

    private static DiscoveredCandidate FromJson(string metadataJson) =>
        new("dhcp", "id", null, System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(metadataJson)!);

    [Theory]
    [InlineData("""{"parameterRequestList":[1,3,6]}""", "6", true)]
    [InlineData("""{"parameterRequestList":[1,3]}""", "6", false)]
    [InlineData("""{"parameterRequestList":6}""", "6", false)]
    [InlineData("""{"parameterRequestList":null}""", "6", false)]
    [InlineData("""{}""", "6", false)]
    public void The_parameter_request_list_is_searched_in_metadata_read_from_json(string metadata, string code, bool expected)
    {
        var criteria = new Dictionary<string, string> { ["parameterRequestListContains"] = code };

        DhcpMatcher.Matches(FromJson(metadata), criteria).Should().Be(expected);
    }

    [Fact]
    public void The_parameter_request_list_is_searched_in_a_plain_collection()
    {
        var criteria = new Dictionary<string, string> { ["parameterRequestListContains"] = "6" };

        DhcpMatcher.Matches(MakeDhcpCandidate(prl: [1, 6]), criteria).Should().BeTrue();
        DhcpMatcher.Matches(MakeDhcpCandidate(prl: [1, 3]), criteria).Should().BeFalse();
    }

    [Fact]
    public void A_candidate_without_a_hostname_never_matches_a_hostname_pattern()
    {
        var criteria = new Dictionary<string, string> { ["hostnamePattern"] = ".*" };

        DhcpMatcher.Matches(FromJson("""{}"""), criteria).Should().BeFalse();
    }
}
