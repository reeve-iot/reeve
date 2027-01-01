using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Locations;
using Reeve.Application.Utility;
using Reeve.Contracts.Devices;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Locations;

public sealed class UserPresenceDeviceRemoval(
    ReeveDbContext dbContext,
    IDeviceModelGate modelGate,
    ILogicalDeviceRealtimeNotifier notifier,
    IDeviceModelAlerts deviceAlerts,
    IDeviceViewerSnapshotProvider viewerSnapshots) : IUserPresenceDeviceRemoval
{
    public async Task<IReadOnlyList<RemovedPresenceDevice>> RemoveInTransactionAsync(Guid userId, CancellationToken cancellationToken)
    {
        var owned = dbContext.UserPresenceDevices
            .Where(reporter => reporter.UserId == userId)
            .Select(reporter => reporter.LogicalDeviceId);
        var ids = await owned.ToListAsync(cancellationToken);
        if (ids.Count == 0)
        {
            return [];
        }

        await modelGate.LockForModelChangeAsync([], ids, cancellationToken);

        var meters = await LogicalDeviceRemoval.MetersReadingFromAsync(dbContext, owned, cancellationToken);
        if (meters.Count > 0)
        {
            throw new LogicalDeviceRemoveRejectedException(ids[0], MeterSourceRefusal.Explain("The user", "their presence device", meters));
        }

        var devices = await dbContext.LogicalDevices
            .Include(device => device.Sources)
            .Where(device => ids.Contains(device.Id))
            .ToListAsync(cancellationToken);
        var removed = devices.Select(device => new RemovedPresenceDevice(device.Id, viewerSnapshots.TryGetViewers(device.Id))).ToList();
        await LogicalDeviceRemoval.RemoveAsync(dbContext, devices, cancellationToken);
        return removed;
    }

    public async Task AnnounceRemovedAsync(IReadOnlyList<RemovedPresenceDevice> devices, CancellationToken cancellationToken)
    {
        if (devices.Count == 0)
        {
            return;
        }

        foreach (var device in devices)
        {
            await notifier.NotifyLogicalDeviceRemovedAsync(
                new LogicalDeviceRemovedEvent(device.LogicalDeviceId), device.Viewers, cancellationToken);
        }

        await deviceAlerts.SyncDevicesAsync(devices.Select(device => device.LogicalDeviceId), cancellationToken);
    }
}
