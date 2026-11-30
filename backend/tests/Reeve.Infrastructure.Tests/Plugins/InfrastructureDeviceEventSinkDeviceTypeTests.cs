using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;
using CanonicalDeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkDeviceTypeTests
{
    private sealed record UnrecognisedDiscoveredDevice(string SourceId, string FriendlyName)
        : TypedDiscoveredDevice(SourceId, FriendlyName);

    [Fact]
    public void GetDeviceType_unmatched_device_falls_back_to_canonical_Unknown()
    {
        var device = new UnrecognisedDiscoveredDevice("0xdeadbeef", "Mystery Device");

        var deviceType = InfrastructureDeviceEventSink.GetDeviceType(device);

        deviceType.Should().Be("Unknown");
        deviceType.Should().NotBe("Generic", "the fallback type is canonical Unknown, never the Generic token");
        Enum.TryParse<CanonicalDeviceType>(deviceType, out var parsed).Should().BeTrue(
            "the persisted fallback type string must round-trip through the canonical DeviceType enum");
        parsed.Should().Be(CanonicalDeviceType.Unknown);
    }
}
