using Reeve.Contracts;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.Household;

public sealed record RoomCount(
    Guid RoomId,
    string Name,
    int SortOrder,
    int DevicesOn,
    int LightsOn,
    int DevicesTotal,
    string Aggregate,
    double FractionOn,
    string? Temperature = null);

public sealed record HouseholdCounts(
    int ThingsPaired,
    int ThingsOn,
    IReadOnlyList<HomeStat> Summary,
    IReadOnlyList<RoomCount> Rooms)
{
    public static HouseholdCounts From(
        IReadOnlyCollection<TypedDeviceSummaryResponse> devices,
        IReadOnlyCollection<RoomResponse> rooms) =>
        From(devices, rooms, _ => true);

    public static HouseholdCounts From(
        IReadOnlyCollection<TypedDeviceSummaryResponse> devices,
        IReadOnlyCollection<RoomResponse> rooms,
        Func<TypedDeviceSummaryResponse, bool> inRooms) =>
        From(devices, rooms, inRooms, []);

    public static HouseholdCounts From(
        IReadOnlyCollection<TypedDeviceSummaryResponse> devices,
        IReadOnlyCollection<RoomResponse> rooms,
        Func<TypedDeviceSummaryResponse, bool> inRooms,
        IReadOnlyCollection<MainMeterDevice> mains)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(rooms);
        ArgumentNullException.ThrowIfNull(inRooms);

        var evaluated = devices
            .Select(d => (Device: d, On: DeviceOnState.Evaluate(d)))
            .ToList();

        var thingsPaired = evaluated.Count;
        var thingsOn = evaluated.Count(e => e.On.IsOn);

        var roomCounts = BuildRooms(evaluated.Where(e => inRooms(e.Device)).ToList(), rooms);
        var summary = HomeSummary.From(devices, mains);

        return new HouseholdCounts(thingsPaired, thingsOn, summary, roomCounts);
    }

    private static List<RoomCount> BuildRooms(
        IReadOnlyList<(TypedDeviceSummaryResponse Device, DeviceOnStateInfo On)> evaluated,
        IReadOnlyCollection<RoomResponse> rooms)
    {
        if (rooms.Count > 0)
        {
            var byRoom = evaluated.ToLookup(e => e.Device.RoomId);
            var listed = rooms.Select(r => (Guid?)r.Id).ToHashSet();
            var unlisted = evaluated
                .Where(e => e.Device.RoomId is not null && !listed.Contains(e.Device.RoomId) && !string.IsNullOrWhiteSpace(e.Device.RoomName))
                .GroupBy(e => e.Device.RoomId!.Value)
                .Select(g => MakeRoomCount(g.Key, g.First().Device.RoomName!, sortOrder: 0, g.ToList()))
                .OrderBy(room => room.Name, StringComparer.Ordinal);
            return rooms
                .OrderBy(r => r.SortOrder)
                .ThenBy(r => r.Name, StringComparer.Ordinal)
                .Select(r =>
                {
                    var members = byRoom[r.Id].ToList();
                    return MakeRoomCount(r.Id, r.Name, r.SortOrder, members);
                })
                .Concat(unlisted)
                .ToList();
        }

        return evaluated
            .Where(e => !string.IsNullOrWhiteSpace(e.Device.RoomName))
            .GroupBy(e => e.Device.RoomName!, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => MakeRoomCount(
                g.Select(e => e.Device.RoomId).FirstOrDefault(id => id is not null) ?? Guid.Empty,
                g.Key,
                sortOrder: 0,
                g.ToList()))
            .ToList();
    }

    private static RoomCount MakeRoomCount(
        Guid roomId,
        string name,
        int sortOrder,
        IReadOnlyList<(TypedDeviceSummaryResponse Device, DeviceOnStateInfo On)> members)
    {
        var total = members.Count;
        var on = members.Count(m => DeviceOnState.CountsAsOn(m.Device, m.On));
        var lightsOn = members.Count(m => HomeReadings.IsLightOn(m.Device));
        var fraction = total > 0 ? (double)on / total : 0.0;
        var reachable = members.Select(m => m.Device).Where(d => !DeviceReachability.IsUnreachable(d));
        var temperature = HomeReadings.Temperature(reachable) is { } reading
            ? CanonicalValueFormatter.Number(reading.Celsius, "celsius")
            : null;
        return new RoomCount(roomId, name, sortOrder, on, lightsOn, total, $"{on} of {total} on", fraction, temperature);
    }
}
