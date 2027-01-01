using Reeve.Application.Devices;

namespace Reeve.Application.Locations;

public interface IUserPresenceDeviceRemoval
{
    Task<IReadOnlyList<RemovedPresenceDevice>> RemoveInTransactionAsync(Guid userId, CancellationToken cancellationToken);

    Task AnnounceRemovedAsync(IReadOnlyList<RemovedPresenceDevice> devices, CancellationToken cancellationToken);
}

public sealed record RemovedPresenceDevice(Guid LogicalDeviceId, DeviceViewers? Viewers);
