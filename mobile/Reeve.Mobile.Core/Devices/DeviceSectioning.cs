using Reeve.Contracts;
using Reeve.Mobile.Core.Household;

namespace Reeve.Mobile.Core.Devices;

public sealed record DeviceSection(
    Guid? RoomId,
    string Header,
    string Aggregate,
    IReadOnlyList<DeviceTileState> Tiles);

public static class DeviceSectioning
{
    public const string NotInARoom = "Not in a room";

    public static IReadOnlyList<DeviceSection> Project(
        IReadOnlyCollection<TypedDeviceSummaryResponse> devices,
        IReadOnlyCollection<RoomResponse> rooms,
        DateTimeOffset nowUtc,
        Guid? selectedRoomId = null)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(rooms);

        var counts = HouseholdCounts.From(devices, rooms);
        var haveRoomsList = rooms.Count > 0;

        var byRoomId = haveRoomsList ? devices.ToLookup(d => d.RoomId) : null;
        var byRoomName = haveRoomsList ? null : devices.ToLookup(d => d.RoomName, StringComparer.Ordinal);

        var sections = new List<DeviceSection>(counts.Rooms.Count + 1);
        foreach (var band in counts.Rooms)
        {
            var members = haveRoomsList
                ? byRoomId![band.RoomId]
                : byRoomName![band.Name];

            var tiles = members
                .OrderBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase)
                .Select(d => DeviceTileState.From(d, nowUtc))
                .ToList();

            Guid? sectionRoomId = band.RoomId == Guid.Empty ? null : band.RoomId;
            sections.Add(new DeviceSection(sectionRoomId, band.Name, DeviceTileGroup.FormatAggregate(band.DevicesOn), tiles));
        }

        var unassignedDevices = devices
            .Where(d => haveRoomsList ? d.RoomId is null : string.IsNullOrWhiteSpace(d.RoomName))
            .ToList();
        if (unassignedDevices.Count > 0)
        {
            var tiles = unassignedDevices
                .OrderBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase)
                .Select(d => DeviceTileState.From(d, nowUtc))
                .ToList();
            var on = unassignedDevices.Count(DeviceOnState.CountsAsOn);
            sections.Add(new DeviceSection(
                RoomId: null,
                Header: NotInARoom,
                Aggregate: DeviceTileGroup.FormatAggregate(on),
                Tiles: tiles));
        }

        if (selectedRoomId is Guid selected)
        {
            return sections.Where(s => s.RoomId == selected).ToList();
        }

        return sections;
    }
}
