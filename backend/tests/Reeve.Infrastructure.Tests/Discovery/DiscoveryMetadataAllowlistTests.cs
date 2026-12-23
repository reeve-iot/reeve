using System.Text.Json;
using AwesomeAssertions;
using Reeve.Infrastructure.Discovery;
using Xunit;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class DiscoveryMetadataAllowlistTests
{
    [Fact]
    public void SerializeMetadata_keeps_unifi_fields_and_drops_unlisted()
    {
        var meta = new Dictionary<string, object?>
        {
            ["mac"] = "AA:BB:CC:DD:EE:FF",
            ["ip"] = "192.168.1.50",
            ["hostname"] = "kitchen-plug",
            ["connectionType"] = "WIRELESS",
            ["oui"] = "AABBCC",
            ["secretToken"] = "should-be-dropped",
        };

        var json = DiscoveryCandidateWriter.SerializeMetadata(meta);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        root.TryGetProperty("mac", out _).Should().BeTrue();
        root.TryGetProperty("ip", out _).Should().BeTrue();
        root.TryGetProperty("hostname", out _).Should().BeTrue();
        root.TryGetProperty("connectionType", out _).Should().BeTrue();
        root.TryGetProperty("oui", out _).Should().BeTrue();
        root.TryGetProperty("secretToken", out _).Should().BeFalse();
    }
}
