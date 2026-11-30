using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class MediaPlayerDescriptorTests
{
    private const string SourceId = "cast/uuid";
    private const string FriendlyName = "Living Room TV";

    [Fact]
    public void Position_and_duration_become_Number_capabilities_with_correct_controllability()
    {
        var discovered = new DiscoveredMediaPlayerDevice(
            SourceId, FriendlyName, SourceTopic: null,
            Position: new DiscoveredNumericFeature("position", "Position", IsControllable: true, MinValue: 0, MaxValue: 213),
            Duration: new DiscoveredNumericFeature("duration", "Duration", IsControllable: false, MinValue: 0, MaxValue: 213));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(discovered);

        descriptor.Should().NotBeNull();
        var pos = descriptor!.Capabilities.Single(c => c.Key == "mediaplayer.position");
        pos.Kind.Should().Be(CapabilityKind.Number);
        pos.Controllable.Should().BeTrue("writing position is a seek");

        var dur = descriptor.Capabilities.Single(c => c.Key == "mediaplayer.duration");
        dur.Kind.Should().Be(CapabilityKind.Number);
        dur.Controllable.Should().BeFalse("duration is read-only");
    }

    [Fact]
    public void Duration_is_always_non_controllable_even_when_discovered_as_controllable()
    {
        var discovered = new DiscoveredMediaPlayerDevice(
            SourceId, FriendlyName, SourceTopic: null,
            Duration: new DiscoveredNumericFeature("duration", "Duration", IsControllable: true, MinValue: 0, MaxValue: 3600));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(discovered);

        descriptor.Should().NotBeNull();
        var dur = descriptor!.Capabilities.Single(c => c.Key == "mediaplayer.duration");
        dur.Controllable.Should().BeFalse("the sink always forces duration to non-controllable");
    }

    [Fact]
    public void Position_and_duration_absent_when_not_discovered()
    {
        var discovered = new DiscoveredMediaPlayerDevice(
            SourceId, FriendlyName, SourceTopic: null,
            Volume: new DiscoveredNumericFeature("volume", "Volume", IsControllable: true, MinValue: 0, MaxValue: 100));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(discovered);

        descriptor.Should().NotBeNull();
        descriptor!.Capabilities.Should().NotContain(c => c.Key == "mediaplayer.position",
            "position was not declared in discovery");
        descriptor.Capabilities.Should().NotContain(c => c.Key == "mediaplayer.duration",
            "duration was not declared in discovery");
    }

    [Fact]
    public void Position_numeric_range_reflects_discovery_bounds()
    {
        var discovered = new DiscoveredMediaPlayerDevice(
            SourceId, FriendlyName, SourceTopic: null,
            Position: new DiscoveredNumericFeature("position", "Position", IsControllable: true, MinValue: 0, MaxValue: 7200, Step: 1));

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(discovered);

        var pos = descriptor!.Capabilities.Single(c => c.Key == "mediaplayer.position");
        pos.Min.Should().Be(0);
        pos.Max.Should().Be(7200);
        pos.Step.Should().Be(1);
    }
}
