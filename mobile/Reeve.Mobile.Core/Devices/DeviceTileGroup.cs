using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;

namespace Reeve.Mobile.Core.Devices;

public sealed class DeviceTileGroup : ObservableCollection<DeviceTileState>
{
    private string aggregate;

    public DeviceTileGroup(Guid? roomId, string header, string aggregate, IEnumerable<DeviceTileState> tiles)
        : base(tiles)
    {
        RoomId = roomId;
        Header = header;
        this.aggregate = aggregate;
    }

    public Guid? RoomId { get; }

    public string Header { get; }

    public string Aggregate
    {
        get => aggregate;
        set
        {
            if (!string.Equals(aggregate, value, StringComparison.Ordinal))
            {
                aggregate = value;
                OnPropertyChanged(new PropertyChangedEventArgs(nameof(Aggregate)));
            }
        }
    }

    public static string FormatAggregate(int on) => $"{on.ToString(CultureInfo.InvariantCulture)} on";

    public static bool TryParseAggregate(string aggregate, out int on)
    {
        on = 0;
        var parts = aggregate.Split(' ');
        return parts.Length == 2
            && string.Equals(parts[1], "on", StringComparison.Ordinal)
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out on);
    }

    public static DeviceTileGroup From(DeviceSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        return new DeviceTileGroup(section.RoomId, section.Header, section.Aggregate, section.Tiles);
    }
}
