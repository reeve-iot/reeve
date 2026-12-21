using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.ViewModels.Controls;

public static class ChannelMemberRows
{
    public static IReadOnlyList<DeviceControlRow> From(IEnumerable<DeviceControlRow> controls, IEnumerable<DeviceControlRow> readings) =>
        controls
            .Where(row => row is not ChannelControlRow && ChannelMemberKeys.IsMember(row.Key))
            .Concat(readings.Where(row => ChannelMemberKeys.IsMember(row.Key)))
            .ToArray();
}
