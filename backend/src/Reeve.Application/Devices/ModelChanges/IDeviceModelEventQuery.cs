using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;

namespace Reeve.Application.Devices.ModelChanges;

public sealed record DeviceModelEventRead(DeviceModelEvent Event, IReadOnlyList<DescriptorDelta> Deltas,
    IReadOnlyDictionary<ChannelRenumberKey, int?> RenumberMap);

public interface IDeviceModelEventQuery
{
    Task<IReadOnlyList<DeviceModelEventRead>> ReadForDeviceAsync(Guid deviceId, int limit, CancellationToken cancellationToken);

    Task<DeviceHistoryAccess> ReadDeviceAccessAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken);
}

public enum DeviceHistoryAccess { Visible, Hidden, Removed }
