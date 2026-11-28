using Reeve.Mobile.Core.Household;

namespace Reeve.Mobile.Core.Devices;

public sealed record RoomChip(string Label, int Count, string? RoomIdValue, bool IsSelected);

public static class RoomChipProjection
{
    public static IReadOnlyList<RoomChip> Build(HouseholdCounts counts, string? selectedRoomId)
    {
        ArgumentNullException.ThrowIfNull(counts);

        var chips = new List<RoomChip>(counts.Rooms.Count + 1)
        {
            new("All", counts.ThingsPaired, null, string.IsNullOrWhiteSpace(selectedRoomId)),
        };

        foreach (var room in counts.Rooms)
        {
            var value = room.RoomId == Guid.Empty ? null : room.RoomId.ToString();
            chips.Add(new RoomChip(
                room.Name,
                room.DevicesTotal,
                value,
                value is not null && value == selectedRoomId));
        }

        return chips;
    }
}
