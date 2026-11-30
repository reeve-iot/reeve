using AwesomeAssertions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class SsdpMatcherTests
{
    private static DiscoveredCandidate MakeSsdpCandidate(string st, string? server = null)
        => new(
            Type: "ssdp",
            Identifier: "uuid:test::some:st",
            SuggestedPluginTypeId: null,
            Metadata: new Dictionary<string, object?>
            {
                ["st"] = st,
                ["address"] = "192.168.1.10",
                ["port"] = 1900,
                ["server"] = (object?)(server ?? "Linux UPnP/1.0")
            });

    [Fact]
    public void Matches_returns_true_when_serviceType_matches()
    {
        var criteria = new Dictionary<string, string> { ["serviceType"] = "urn:dial-multiscreen-org:device:dial:1" };
        var candidate = MakeSsdpCandidate("urn:dial-multiscreen-org:device:dial:1");

        SsdpMatcher.Matches(candidate, criteria).Should().BeTrue();
    }

    [Fact]
    public void Matches_returns_false_when_serviceType_mismatches()
    {
        var criteria = new Dictionary<string, string> { ["serviceType"] = "urn:schemas-upnp-org:device:MediaRenderer:1" };
        var candidate = MakeSsdpCandidate("urn:dial-multiscreen-org:device:dial:1");

        SsdpMatcher.Matches(candidate, criteria).Should().BeFalse();
    }

    [Fact]
    public void Matches_returns_true_for_serverPattern_regex()
    {
        var criteria = new Dictionary<string, string> { ["serverPattern"] = "Roku/.*" };
        var candidate = MakeSsdpCandidate("urn:roku-com:device:player:1-0", "Roku/9.2.0 UPnP/1.0");

        SsdpMatcher.Matches(candidate, criteria).Should().BeTrue();
    }

    [Fact]
    public void Matches_returns_false_when_type_is_not_ssdp()
    {
        var criteria = new Dictionary<string, string> { ["serviceType"] = "something" };
        var candidate = new DiscoveredCandidate("usb", "id", null, new Dictionary<string, object?> { ["st"] = "something" });

        SsdpMatcher.Matches(candidate, criteria).Should().BeFalse();
    }

    [Fact]
    public void Matches_returns_true_with_no_criteria()
    {
        var candidate = MakeSsdpCandidate("ssdp:all");
        SsdpMatcher.Matches(candidate, new Dictionary<string, string>()).Should().BeTrue();
    }
}
