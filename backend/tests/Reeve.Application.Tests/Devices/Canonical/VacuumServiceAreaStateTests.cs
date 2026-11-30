using AwesomeAssertions;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Xunit;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices.Canonical;

public sealed class VacuumServiceAreaStateTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-03T21:00:00Z");

    [Fact]
    public void The_queued_rooms_are_projected_as_a_TokenSet()
    {
        var vacuum = VacuumWith(new[] { "kitchen", "hallway" });

        var map = CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(vacuum), SelectedAreasDescriptor);

        map["vacuum.selectedAreas"].Should().NotBeNull();
        map["vacuum.selectedAreas"]!.Kind.Should().Be(CapabilityKind.TokenSet);
        map["vacuum.selectedAreas"]!.Tokens.Should().Equal("kitchen", "hallway");
    }

    [Fact]
    public void An_empty_selection_projects_as_an_empty_set_because_that_means_the_whole_home()
    {
        var vacuum = VacuumWith(Array.Empty<string>());

        var map = CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(vacuum), SelectedAreasDescriptor);

        map["vacuum.selectedAreas"].Should().NotBeNull();
        map["vacuum.selectedAreas"]!.Tokens.Should().BeEmpty();
    }

    [Fact]
    public void A_nameless_area_is_dropped_from_the_selection_exactly_as_it_is_from_the_offer()
    {
        var vacuum = VacuumWith(new[] { "kitchen", "   ", "" });

        var map = CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(vacuum), SelectedAreasDescriptor);

        map["vacuum.selectedAreas"]!.Tokens.Should().Equal("kitchen");
    }

    [Fact]
    public void A_selection_of_nothing_but_nameless_areas_is_not_reported_as_the_whole_home()
    {
        var vacuum = VacuumWith(new[] { "   ", "" });

        var map = CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(vacuum), SelectedAreasDescriptor);

        map["vacuum.selectedAreas"]!.Tokens.Should().NotBeEmpty();
    }

    [Fact]
    public void A_vacuum_that_never_reported_its_areas_projects_no_value_at_all()
    {
        var vacuum = VacuumWith(null);

        var map = CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(vacuum), SelectedAreasDescriptor);

        map.Should().ContainKey("vacuum.selectedAreas");
        map["vacuum.selectedAreas"].Should().BeNull();
    }

    [Fact]
    public void Duplicate_room_names_collapse_so_the_count_and_the_visible_chips_agree()
    {
        var vacuum = VacuumWith(new[] { "Sypialnia", "Kuchnia", "Sypialnia" });

        var map = CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(vacuum), SelectedAreasDescriptor);

        map["vacuum.selectedAreas"]!.Tokens.Should().Equal("Sypialnia", "Kuchnia");
    }

    [Fact]
    public void The_room_underway_is_projected_from_the_device_not_synthesised_by_a_caller()
    {
        var vacuum = VacuumInRoom("Kuchnia");

        var map = CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(vacuum), CurrentAreaDescriptor);

        map["vacuum.currentArea"].Should().NotBeNull();
        map["vacuum.currentArea"]!.Kind.Should().Be(CapabilityKind.OpenEnum);
        map["vacuum.currentArea"]!.Text.Should().Be("Kuchnia");
    }

    [Fact]
    public void A_vacuum_between_rooms_projects_no_current_room()
    {
        var vacuum = VacuumInRoom(null);

        var map = CanonicalDeviceStateMap.Build(CanonicalDeviceStateReader.From(vacuum), CurrentAreaDescriptor);

        map.Should().ContainKey("vacuum.currentArea");
        map["vacuum.currentArea"].Should().BeNull();
    }

    private static CapabilityAvailabilityDescriptor CurrentAreaDescriptor =>
        new(DeviceType.Vacuum, new[]
        {
            new CapabilityAvailability(
                "vacuum.currentArea", CapabilityKind.OpenEnum, Controllable: false, Label: "Current area"),
        });

    private static CanonicalContracts.VacuumDevice VacuumInRoom(string? room) =>
        new(Guid.NewGuid(), "vacuum-1", "Robovac", Online: true, LastUpdateUtc: Now) { CurrentArea = room };

    private static CapabilityAvailabilityDescriptor SelectedAreasDescriptor =>
        new(DeviceType.Vacuum, new[]
        {
            new CapabilityAvailability(
                "vacuum.selectedAreas", CapabilityKind.TokenSet, Controllable: true, Label: "Selected areas"),
        });

    private static CanonicalContracts.VacuumDevice VacuumWith(IReadOnlyList<string>? areas) =>
        new(Guid.NewGuid(), "vacuum-1", "Robovac", Online: true, LastUpdateUtc: Now) { SelectedAreas = areas };
}
