using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Household;

namespace Reeve.Mobile.Tests;

public sealed class RoomChipProjectionTests
{
    private static CapabilityAvailabilityDescriptor LightDescriptor() =>
        new(DeviceType.Light, [new CapabilityAvailability("light.isOn", CapabilityKind.Toggle, Controllable: true, "Power")]);

    private static IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> LightState(bool on) =>
        new Dictionary<string, CanonicalCapabilityStateValue?>(StringComparer.OrdinalIgnoreCase)
        {
            ["light.isOn"] = new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: on),
        };

    private static TypedDeviceSummaryResponse Light(Guid id, bool on, Guid roomId, string roomName) =>
        new(
            Id: id,
            SourceId: "src-" + id.ToString("N")[..6],
            FriendlyName: "Lamp",
            DeviceType: "light",
            Availability: "online",
            RoomId: roomId,
            RoomName: roomName,
            CategoryId: null,
            CategoryKey: null,
            CategoryName: null,
            CapturedAtUtc: DateTimeOffset.UnixEpoch,
            LastSeenAtUtc: DateTimeOffset.UnixEpoch,
            Freshness: "fresh",
            IsControllable: true,
            EffectiveAccess: new EffectiveDeviceAccessResponse(id, true, true, "test", null),
            UnmappedProperties: Array.Empty<UnmappedPropertyResponse>(),
            Capabilities: null,
            AvailabilityDescriptor: LightDescriptor(),
            CanonicalState: LightState(on));

    private static readonly Guid Kitchen = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Living = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Lamp = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    private static RoomResponse[] Rooms() =>
    [
        TestData.CreateRoom(Kitchen, "Kitchen", 1),
        TestData.CreateRoom(Living, "Living room", 2),
    ];

    [Fact]
    public void Build_carries_the_all_chip_then_one_chip_per_room_with_its_total()
    {
        var devices = new[]
        {
            Light(Lamp, on: true, Kitchen, "Kitchen"),
            Light(Guid.NewGuid(), on: false, Kitchen, "Kitchen"),
            Light(Guid.NewGuid(), on: true, Living, "Living room"),
        };
        var counts = HouseholdCounts.From(devices, Rooms());

        var chips = RoomChipProjection.Build(counts, selectedRoomId: null);

        chips.Should().Equal(
            new RoomChip("All", 3, null, true),
            new RoomChip("Kitchen", 2, Kitchen.ToString(), false),
            new RoomChip("Living room", 1, Living.ToString(), false));
    }

    [Fact]
    public void Build_marks_the_selected_room_chip_and_deselects_all()
    {
        var devices = new[] { Light(Lamp, on: true, Kitchen, "Kitchen") };
        var counts = HouseholdCounts.From(devices, Rooms());

        var chips = RoomChipProjection.Build(counts, selectedRoomId: Kitchen.ToString());

        chips[0].IsSelected.Should().BeFalse("the All chip is only selected with no room filter");
        chips.Single(c => c.RoomIdValue == Kitchen.ToString()).IsSelected.Should().BeTrue();
    }

    [Fact]
    public void Build_is_invariant_under_a_state_only_push_so_a_chip_rebuild_would_be_pure_flicker()
    {
        var lampOff = Light(Lamp, on: false, Kitchen, "Kitchen");
        var others = new[] { Light(Guid.NewGuid(), on: false, Living, "Living room") };

        var before = RoomChipProjection.Build(
            HouseholdCounts.From([lampOff, .. others], Rooms()), selectedRoomId: null);

        var lampOn = lampOff with { CanonicalState = LightState(on: true) };
        var after = RoomChipProjection.Build(
            HouseholdCounts.From([lampOn, .. others], Rooms()), selectedRoomId: null);

        after.Should().Equal(before,
            "chips depend only on membership/total/selection, so a state push cannot change them");
    }
}
