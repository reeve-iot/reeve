using Reeve.Contracts;

namespace Reeve.Mobile.Core.Devices;

public static class DeviceGroupPatcher
{
    public static bool TryPatch(
        IReadOnlyList<DeviceTileGroup> groups,
        TypedDeviceSummaryResponse previous,
        TypedDeviceSummaryResponse updated,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(updated);

        if (previous.Id != updated.Id)
        {
            return false;
        }

        foreach (var group in groups)
        {
            var tileIndex = IndexOfTile(group, updated.Id);
            if (tileIndex < 0)
            {
                continue;
            }

            var wasOn = DeviceOnState.CountsAsOn(previous);
            var nowOn = DeviceOnState.CountsAsOn(updated);
            var delta = (nowOn ? 1 : 0) - (wasOn ? 1 : 0);

            var aggregate = group.Aggregate;
            if (delta != 0 && !TryShiftAggregate(group.Aggregate, delta, out aggregate))
            {
                return false;
            }

            group[tileIndex] = DeviceTileState.From(updated, nowUtc);
            if (delta != 0)
            {
                group.Aggregate = aggregate;
            }

            return true;
        }

        return false;
    }

    private static int IndexOfTile(IReadOnlyList<DeviceTileState> tiles, Guid deviceId)
    {
        for (var i = 0; i < tiles.Count; i++)
        {
            if (tiles[i].DeviceId == deviceId)
            {
                return i;
            }
        }

        return -1;
    }

    private static bool TryShiftAggregate(string aggregate, int delta, out string shifted)
    {
        shifted = aggregate;
        if (!DeviceTileGroup.TryParseAggregate(aggregate, out var on))
        {
            return false;
        }

        shifted = DeviceTileGroup.FormatAggregate(on + delta);
        return true;
    }
}
