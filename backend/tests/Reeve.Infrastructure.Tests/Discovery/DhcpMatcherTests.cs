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
}
