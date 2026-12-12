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

    private static DiscoveredCandidate FromJson(string metadataJson) =>
        new("ble", "id", null, System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object?>>(metadataJson)!);

    [Theory]
    [InlineData("""{"manufacturerData":{"2596":"0A0B0CDEAD"}}""", "0a0b", true)]
    [InlineData("""{"manufacturerData":{"2596":"0A0B0CDEAD"}}""", "FFFF", false)]
    [InlineData("""{"manufacturerData":{"2596":null,"1":"FFFF"}}""", "FFFF", true)]
    [InlineData("""{"manufacturerData":"0A0B"}""", "0A0B", false)]
    [InlineData("""{"manufacturerData":null}""", "0A0B", false)]
    [InlineData("""{}""", "0A0B", false)]
    public void Manufacturer_data_prefix_is_matched_against_metadata_read_from_json(string metadata, string prefix, bool expected)
    {
        var criteria = new Dictionary<string, string> { ["manufacturerDataPrefix"] = prefix };

        BleMatcher.Matches(FromJson(metadata), criteria).Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"serviceUUIDs":["180d","180A"]}""", "180D", true)]
    [InlineData("""{"serviceUUIDs":["180A"]}""", "180D", false)]
    [InlineData("""{"serviceUUIDs":"180D"}""", "180D", false)]
    [InlineData("""{}""", "180D", false)]
    public void Service_uuid_is_matched_case_insensitively_against_metadata_read_from_json(string metadata, string uuid, bool expected)
    {
        var criteria = new Dictionary<string, string> { ["serviceUuid"] = uuid };

        BleMatcher.Matches(FromJson(metadata), criteria).Should().Be(expected);
    }

    [Fact]
    public void A_candidate_without_a_name_never_matches_a_name_pattern()
    {
        var criteria = new Dictionary<string, string> { ["namePattern"] = ".*" };

        BleMatcher.Matches(FromJson("""{}"""), criteria).Should().BeFalse();
    }

    [Fact]
    public void Every_given_criterion_must_hold_for_a_match()
    {
        var criteria = new Dictionary<string, string> { ["serviceUuid"] = "180D", ["namePattern"] = "Govee.*" };

        BleMatcher.Matches(MakeBleCandidate(name: "Govee_1", serviceUuids: ["180D"]), criteria).Should().BeTrue();
        BleMatcher.Matches(MakeBleCandidate(name: "Other", serviceUuids: ["180D"]), criteria).Should().BeFalse();
        BleMatcher.Matches(MakeBleCandidate(name: "Govee_1", serviceUuids: ["180A"]), criteria).Should().BeFalse();
    }
}
