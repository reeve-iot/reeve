using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class VacuumOptionMetadataDescriptorTests
{
    private const string SourceId = "matter/0x7b/1";
    private static readonly string[] Rooms = { "Kuchnia", "Salon" };
    private static readonly CapabilityOption[] RoomOptions = { new("Kuchnia", "3"), new("Salon", "11") };

    private static DiscoveredVacuumDevice Vacuum(params CapabilityOption[] modeOptions) =>
        new(SourceId, "Dreame X50", SourceTopic: null,
            FanSpeed: new DiscoveredEnumFeature("clean_mode", "Clean Mode", true, new[] { "Vacuum", "Mop" }) { Options = modeOptions })
        {
            SelectedAreas = new DiscoveredTokenSetFeature("selected_areas", "Rooms", true, Rooms) { Options = RoomOptions },
            CurrentArea = new DiscoveredEnumFeature("current_area", "Current Room", false, Rooms) { Options = RoomOptions },
        };

    [Fact]
    public void All_three_option_lists_ride_through()
    {
        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(
            Vacuum(new("Vacuum", "1", ["vacuum"]), new("Mop", "7", ["mop"])))!;

        descriptor.Capabilities.Single(c => c.Key == "vacuum.selectedAreas").Options.Should().BeEquivalentTo(RoomOptions);
        descriptor.Capabilities.Single(c => c.Key == "vacuum.currentArea").Options.Should().BeEquivalentTo(RoomOptions);
        descriptor.Capabilities.Single(c => c.Key == "vacuum.fanSpeed").Options!.Select(o => o.SourceId).Should().Equal("1", "7");
    }

    [Fact]
    public void Dropped_metadata_is_reported_to_the_caller()
    {
        var drops = new List<string>();

        InfrastructureDeviceEventSink.BuildCapabilityDescriptor(Vacuum(new CapabilityOption("Vacuum", "1", ["turbo"])), drops);

        drops.Should().ContainSingle().Which.Should().StartWith("vacuum.fanSpeed:");
    }

    [Fact]
    public void Another_device_type_gets_no_options_even_when_its_feature_carries_some()
    {
        var light = new DiscoveredLightDevice(SourceId, "Lamp", SourceTopic: null,
            State: new DiscoveredToggleFeature("state", "State", true))
        {
            Effect = new DiscoveredEnumFeature("effect", "Effect", true, new[] { "blink" }) { Options = [new("blink", "1")] },
        };

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(light)!;

        descriptor.Capabilities.Single(c => c.Key == "light.effect").Options.Should().BeNull();
    }
}
