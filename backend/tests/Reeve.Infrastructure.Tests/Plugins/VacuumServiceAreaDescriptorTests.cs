using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class VacuumServiceAreaDescriptorTests
{
    private const string SourceId = "matter/0x7b/1";
    private const string FriendlyName = "Dreame X50";

    private static readonly string[] Rooms = { "Kuchnia", "Salon", "Przedpokój" };

    [Fact]
    public void The_rooms_become_a_controllable_TokenSet_carrying_the_device_names()
    {
        var discovered = new DiscoveredVacuumDevice(SourceId, FriendlyName, SourceTopic: null)
        {
            SelectedAreas = new DiscoveredTokenSetFeature(
                "selected_areas", "Rooms", IsControllable: true, Rooms),
        };

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(discovered);

        var areas = descriptor!.Capabilities.Single(c => c.Key == "vacuum.selectedAreas");
        areas.Kind.Should().Be(CapabilityKind.TokenSet);
        areas.Controllable.Should().BeTrue("picking rooms is the whole point of the capability");
        areas.AllowedTokens.Should().Equal(Rooms);
    }

    [Fact]
    public void The_room_underway_is_read_only_whatever_the_driver_claims()
    {
        var discovered = new DiscoveredVacuumDevice(SourceId, FriendlyName, SourceTopic: null)
        {
            CurrentArea = new DiscoveredEnumFeature("current_area", "Current area", IsControllable: true, Rooms),
        };

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(discovered);

        var current = descriptor!.Capabilities.Single(c => c.Key == "vacuum.currentArea");
        current.Kind.Should().Be(CapabilityKind.OpenEnum);
        current.Controllable.Should().BeFalse();
    }

    [Fact]
    public void A_vacuum_that_advertises_no_area_names_at_all_still_registers()
    {
        var discovered = new DiscoveredVacuumDevice(SourceId, FriendlyName, SourceTopic: null)
        {
            SelectedAreas = new DiscoveredTokenSetFeature(
                "selected_areas", "Rooms", IsControllable: true, AllowedValues: null!),
            CurrentArea = new DiscoveredEnumFeature(
                "current_area", "Current area", IsControllable: false, AllowedValues: null!),
        };

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(discovered);

        descriptor!.Capabilities.Single(c => c.Key == "vacuum.selectedAreas").AllowedTokens.Should().BeNull();
        descriptor.Capabilities.Should().Contain(c => c.Key == "vacuum.currentArea");
    }

    [Fact]
    public void A_nameless_area_is_dropped_rather_than_taking_the_whole_device_down()
    {
        var discovered = new DiscoveredVacuumDevice(SourceId, FriendlyName, SourceTopic: null)
        {
            SelectedAreas = new DiscoveredTokenSetFeature(
                "selected_areas", "Rooms", IsControllable: true, new[] { "Kuchnia", null!, "  ", "Salon" }),
        };

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(discovered);

        descriptor.Should().NotBeNull("a room with no name must not cost the resident every other room");
        descriptor!.Capabilities.Single(c => c.Key == "vacuum.selectedAreas")
            .AllowedTokens.Should().Equal("Kuchnia", "Salon");
    }

    [Fact]
    public void The_rooms_reach_the_capability_row_as_allowed_values()
    {
        var discovered = new DiscoveredVacuumDevice(SourceId, FriendlyName, SourceTopic: null)
        {
            SelectedAreas = new DiscoveredTokenSetFeature(
                "selected_areas", "Rooms", IsControllable: true, Rooms),
        };

        var definitions = Reeve.Infrastructure.Devices.DeviceCapabilityRows.FromDescriptor(
            InfrastructureDeviceEventSink.BuildCapabilityDescriptor(discovered)).ToList();

        definitions.Single(d => d.Key == "vacuum.selectedAreas").AllowedValues.Should().Equal(Rooms);
    }

    [Fact]
    public void A_vacuum_without_service_areas_declares_neither_capability()
    {
        var discovered = new DiscoveredVacuumDevice(SourceId, FriendlyName, SourceTopic: null);

        var descriptor = InfrastructureDeviceEventSink.BuildCapabilityDescriptor(discovered);

        descriptor!.Capabilities.Should().NotContain(c => c.Key == "vacuum.selectedAreas");
        descriptor.Capabilities.Should().NotContain(c => c.Key == "vacuum.currentArea");
    }
}
