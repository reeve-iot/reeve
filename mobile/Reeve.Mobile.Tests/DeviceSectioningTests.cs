using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class DeviceSectioningTests
{
    private static readonly DateTimeOffset CapturedAt = new(2026, 7, 23, 9, 30, 0, TimeSpan.Zero);

    private static TypedDeviceSummaryResponse Device(Guid? roomId, string? roomName, string friendlyName)
        => TestData.CreateTypedDeviceSummary(Guid.NewGuid(), roomId, roomName, null, null) with { FriendlyName = friendlyName };

    [Fact]
    public void Project_orders_sections_by_sort_order_then_name_and_tiles_by_friendly_name()
    {
        var kitchen = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var living = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var rooms = new[]
        {
            TestData.CreateRoom(living, "Living room", 1),
            TestData.CreateRoom(kitchen, "Kitchen", 2),
        };
        var devices = new[]
        {
            Device(kitchen, "Kitchen", "Zebra lamp"),
            Device(kitchen, "Kitchen", "Apple lamp"),
            Device(living, "Living room", "Sofa lamp"),
        };

        var sections = DeviceSectioning.Project(devices, rooms, CapturedAt);

        sections.Select(s => s.Header).Should().ContainInOrder("Living room", "Kitchen");
        sections.Single(s => s.Header == "Kitchen").Tiles.Select(t => t.Name)
            .Should().ContainInOrder("Apple lamp", "Zebra lamp");
    }

    [Fact]
    public void Project_renders_every_room_including_a_zero_device_room()
    {
        var kitchen = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var empty = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var rooms = new[]
        {
            TestData.CreateRoom(kitchen, "Kitchen", 1),
            TestData.CreateRoom(empty, "Garage", 2),
        };
        var devices = new[] { Device(kitchen, "Kitchen", "Ceiling light") };

        var sections = DeviceSectioning.Project(devices, rooms, CapturedAt);

        sections.Should().HaveCount(2);
        var garage = sections.Single(s => s.Header == "Garage");
        garage.Tiles.Should().BeEmpty();
        garage.Aggregate.Should().Be("0 on");
    }

    [Fact]
    public void Project_tiles_are_device_tile_state_projections()
    {
        var kitchen = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var device = Device(kitchen, "Kitchen", "Ceiling light");
        var rooms = new[] { TestData.CreateRoom(kitchen, "Kitchen", 1) };

        var sections = DeviceSectioning.Project([device], rooms, CapturedAt);

        var tile = sections.Single().Tiles.Single();
        tile.Should().BeEquivalentTo(DeviceTileState.From(device, CapturedAt));
    }

    [Fact]
    public void Project_an_unreachable_device_flows_through_to_its_tile()
    {
        var kitchen = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var device = Device(kitchen, "Kitchen", "Ceiling light");
        var rooms = new[] { TestData.CreateRoom(kitchen, "Kitchen", 1) };

        var sections = DeviceSectioning.Project([device with { Availability = "Offline" }], rooms, CapturedAt);

        sections.Single().Tiles.Single().Visual.Should().Be(DeviceTileVisualState.OfflineStale);
    }

    [Fact]
    public void Project_with_a_selected_room_returns_only_that_section()
    {
        var kitchen = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var living = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var rooms = new[]
        {
            TestData.CreateRoom(kitchen, "Kitchen", 1),
            TestData.CreateRoom(living, "Living room", 2),
        };
        var devices = new[]
        {
            Device(kitchen, "Kitchen", "Ceiling light"),
            Device(living, "Living room", "Sofa lamp"),
        };

        var sections = DeviceSectioning.Project(devices, rooms, CapturedAt, selectedRoomId: living);

        sections.Should().ContainSingle();
        sections.Single().Header.Should().Be("Living room");
        sections.Single().RoomId.Should().Be(living);
    }

    [Fact]
    public void Project_unassigned_devices_get_a_trailing_section_with_null_room_id()
    {
        var kitchen = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var rooms = new[] { TestData.CreateRoom(kitchen, "Kitchen", 1) };
        var devices = new[]
        {
            Device(kitchen, "Kitchen", "Ceiling light"),
            Device(null, null, "New plug"),
        };

        var sections = DeviceSectioning.Project(devices, rooms, CapturedAt);

        sections.Last().Header.Should().Be(DeviceSectioning.NotInARoom);
        sections.Last().RoomId.Should().BeNull();
        sections.Last().Tiles.Should().ContainSingle().Which.Name.Should().Be("New plug");
    }

    [Fact]
    public void Project_routes_each_device_to_exactly_its_own_room_section()
    {
        var rooms = Enumerable.Range(0, 6)
            .Select(i => TestData.CreateRoom(
                Guid.Parse($"1000000{i}-0000-0000-0000-000000000000"), $"Room {i}", i))
            .ToArray();
        var devices = rooms
            .SelectMany((r, i) => new[]
            {
                Device(r.Id, r.Name, $"{r.Name} device A"),
                Device(r.Id, r.Name, $"{r.Name} device B"),
            })
            .ToArray();

        var sections = DeviceSectioning.Project(devices, rooms, CapturedAt);

        foreach (var room in rooms)
        {
            var section = sections.Single(s => s.RoomId == room.Id);
            section.Tiles.Select(t => t.Name)
                .Should().BeEquivalentTo(new[] { $"{room.Name} device A", $"{room.Name} device B" });
        }
        sections.Sum(s => s.Tiles.Count).Should().Be(devices.Length);
    }

    [Fact]
    public void Project_name_fallback_routes_each_device_to_exactly_its_own_room_section()
    {
        var devices = Enumerable.Range(0, 6)
            .SelectMany(i => new[]
            {
                Device(Guid.NewGuid(), $"Room {i}", $"Room {i} device A"),
                Device(Guid.NewGuid(), $"Room {i}", $"Room {i} device B"),
            })
            .ToArray();

        var sections = DeviceSectioning.Project(devices, rooms: [], CapturedAt);

        for (var i = 0; i < 6; i++)
        {
            var section = sections.Single(s => s.Header == $"Room {i}");
            section.Tiles.Select(t => t.Name)
                .Should().BeEquivalentTo(new[] { $"Room {i} device A", $"Room {i} device B" });
        }
        sections.Sum(s => s.Tiles.Count).Should().Be(devices.Length);
    }

    [Fact]
    public void Project_with_no_rooms_list_synthesises_sections_from_room_name()
    {
        var kitchen = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var living = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var devices = new[]
        {
            Device(kitchen, "Kitchen", "Ceiling light"),
            Device(living, "Living room", "Sofa lamp"),
            Device(null, null, "New plug"),
        };

        var sections = DeviceSectioning.Project(devices, rooms: [], CapturedAt);

        sections.Select(s => s.Header).Should().ContainInOrder("Kitchen", "Living room", DeviceSectioning.NotInARoom);
        sections.Single(s => s.Header == "Kitchen").RoomId.Should().Be(kitchen);

        var kitchenOnly = DeviceSectioning.Project(devices, rooms: [], CapturedAt, selectedRoomId: kitchen);
        kitchenOnly.Should().ContainSingle().Which.Header.Should().Be("Kitchen");
    }
}
