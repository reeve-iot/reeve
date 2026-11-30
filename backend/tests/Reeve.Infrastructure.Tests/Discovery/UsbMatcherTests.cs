using AwesomeAssertions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class UsbMatcherTests
{
    private static DiscoveredCandidate MakeUsbCandidate(string vendor, string product, string? serial = null)
        => new(
            Type: "usb",
            Identifier: $"{vendor}:{product}:{serial ?? "devpath"}",
            SuggestedPluginTypeId: null,
            Metadata: new Dictionary<string, object?>
            {
                ["vendor"] = vendor,
                ["product"] = product,
                ["serial"] = (object?)(serial ?? ""),
                ["manufacturer"] = "Silicon Labs",
                ["productName"] = "CP210x UART Bridge"
            });

    [Fact]
    public void Matches_aeotec_z_stick_7_by_vendor_and_product()
    {
        var criteria = new Dictionary<string, string>
        {
            ["vendor"] = "0658",
            ["product"] = "0200"
        };
        var candidate = MakeUsbCandidate("0658", "0200", "AABB112233");

        UsbMatcher.Matches(candidate, criteria).Should().BeTrue();
    }

    [Fact]
    public void Matches_returns_false_when_vendor_mismatches()
    {
        var criteria = new Dictionary<string, string> { ["vendor"] = "0658", ["product"] = "0200" };
        var candidate = MakeUsbCandidate("0403", "6001");

        UsbMatcher.Matches(candidate, criteria).Should().BeFalse();
    }

    [Fact]
    public void Matches_returns_false_when_type_is_not_usb()
    {
        var criteria = new Dictionary<string, string> { ["vendor"] = "0658" };
        var candidate = new DiscoveredCandidate("ssdp", "id", null, new Dictionary<string, object?> { ["vendor"] = "0658" });

        UsbMatcher.Matches(candidate, criteria).Should().BeFalse();
    }

    [Fact]
    public void Matches_with_serialPattern_matches_when_serial_matches_regex()
    {
        var criteria = new Dictionary<string, string>
        {
            ["vendor"] = "0658",
            ["serialPattern"] = @"^AABB.*"
        };
        var candidate = MakeUsbCandidate("0658", "0200", "AABB112233");

        UsbMatcher.Matches(candidate, criteria).Should().BeTrue();
    }

    [Fact]
    public void Matches_returns_false_when_serial_does_not_match_pattern()
    {
        var criteria = new Dictionary<string, string>
        {
            ["vendor"] = "0658",
            ["serialPattern"] = @"^XYZ.*"
        };
        var candidate = MakeUsbCandidate("0658", "0200", "AABB112233");

        UsbMatcher.Matches(candidate, criteria).Should().BeFalse();
    }
}
