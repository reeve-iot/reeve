using System.Diagnostics.CodeAnalysis;

namespace Reeve.Infrastructure.Devices.Grains;

public sealed class UnwrittenDeviceStates(IEnumerable<DeviceStateRow> rows)
{
    private readonly Dictionary<(Guid SourceId, Guid LogicalDeviceId), DeviceStateRow> rows =
        rows.ToDictionary(row => (row.SourceId, row.LogicalDeviceId));

    public static UnwrittenDeviceStates None { get; } = new([]);

    public bool TryGet(Guid sourceId, Guid logicalDeviceId, [NotNullWhen(true)] out DeviceStateRow? row) =>
        rows.TryGetValue((sourceId, logicalDeviceId), out row);
}
