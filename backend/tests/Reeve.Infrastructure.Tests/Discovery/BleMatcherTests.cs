using AwesomeAssertions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class BleMatcherTests
{
    private static DiscoveredCandidate MakeBleCandidate(
        string? name = null,
        Dictionary<string, object?>? mfgData = null,
        string[]? serviceUuids = null)
        => new(
            Type: "ble",
            Identifier: "hash-of-mac",
            SuggestedPluginTypeId: null,
            Metadata: new Dictionary<string, object?>
            {
                ["rssi"] = -65,
                ["name"] = (object?)(name ?? ""),
                ["manufacturerData"] = (object?)(mfgData ?? new Dictionary<string, object?>()),
                ["serviceUUIDs"] = (object?)(serviceUuids ?? Array.Empty<string>())
            });

    [Fact]
    public void Matches_by_namePattern_regex()
    {
        var criteria = new Dictionary<string, string> { ["namePattern"] = "Govee_H.*" };
        var candidate = MakeBleCandidate(name: "Govee_H5179_AABB");

        BleMatcher.Matches(candidate, criteria).Should().BeTrue();
    }

    [Fact]
    public void Matches_returns_false_when_name_does_not_match_pattern()
    {
        var criteria = new Dictionary<string, string> { ["namePattern"] = "RuuviTag.*" };
        var candidate = MakeBleCandidate(name: "Govee_H5179_AABB");

        BleMatcher.Matches(candidate, criteria).Should().BeFalse();
    }

    [Fact]
    public void Matches_returns_false_when_type_is_not_ble()
    {
        var criteria = new Dictionary<string, string> { ["namePattern"] = ".*" };
        var candidate = new DiscoveredCandidate("usb", "id", null, new Dictionary<string, object?> { ["name"] = "test" });

        BleMatcher.Matches(candidate, criteria).Should().BeFalse();
    }

    [Fact]
    public void Matches_returns_true_with_empty_criteria()
    {
        var candidate = MakeBleCandidate();
        BleMatcher.Matches(candidate, new Dictionary<string, string>()).Should().BeTrue();
    }

    [Fact]
    public void BleMatcher_ManufacturerDataPrefix_PositiveMatch()
    {
        var mfgData = new Dictionary<string, object?> { ["2596"] = (object?)"0A0B0CDEAD" };
        var candidate = MakeBleCandidate(mfgData: mfgData);
        var criteria = new Dictionary<string, string> { ["manufacturerDataPrefix"] = "0A0B" };

        BleMatcher.Matches(candidate, criteria).Should().BeTrue(
            because: "manufacturer data starts with the prefix '0A0B'");
    }

    [Fact]
    public void BleMatcher_ManufacturerDataPrefix_NegativeMatch()
    {
        var mfgData = new Dictionary<string, object?> { ["2596"] = (object?)"0A0B0CDEAD" };
        var candidate = MakeBleCandidate(mfgData: mfgData);
        var criteria = new Dictionary<string, string> { ["manufacturerDataPrefix"] = "FFFF" };

        BleMatcher.Matches(candidate, criteria).Should().BeFalse(
            because: "manufacturer data does not start with 'FFFF'");
    }

    [Fact]
    public void BleMatcher_ServiceUuid_PositiveMatch()
    {
        var candidate = MakeBleCandidate(serviceUuids: ["180D", "180A"]);
        var criteria = new Dictionary<string, string> { ["serviceUuid"] = "180D" };

        BleMatcher.Matches(candidate, criteria).Should().BeTrue(
            because: "the candidate's serviceUUIDs array contains '180D'");
    }

    [Fact]
    public void BleMatcher_ServiceUuid_NegativeMatch()
    {
        var candidate = MakeBleCandidate(serviceUuids: ["180D", "180A"]);
        var criteria = new Dictionary<string, string> { ["serviceUuid"] = "FFFE" };

        BleMatcher.Matches(candidate, criteria).Should().BeFalse(
            because: "the candidate's serviceUUIDs array does not contain 'FFFE'");
    }
}
