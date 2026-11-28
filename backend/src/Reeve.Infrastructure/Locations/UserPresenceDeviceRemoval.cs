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
    IDeviceHistorySweepSignal historySweep,
    IDeviceModelAlerts deviceAlerts) : IUserPresenceDeviceRemoval
{
    public async Task<IReadOnlyList<Guid>> RemoveInTransactionAsync(Guid userId, CancellationToken cancellationToken)
    {
        var owned = dbContext.UserPresenceDevices
            .Where(reporter => reporter.UserId == userId)
            .Select(reporter => reporter.LogicalDeviceId);
        var ids = await owned.ToListAsync(cancellationToken);
        if (ids.Count == 0)
        {
            return ids;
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
        foreach (var device in devices)
        {
            await LogicalDeviceRemoval.DeleteMergeSuggestionsAsync(dbContext, device.Id, cancellationToken);
        }

        await LogicalDeviceRemoval.RemoveAsync(dbContext, devices, cancellationToken);
        return devices.Select(device => device.Id).ToList();
    }

    public async Task AnnounceRemovedAsync(IReadOnlyList<Guid> logicalDeviceIds, CancellationToken cancellationToken)
    {
        if (logicalDeviceIds.Count == 0)
        {
            return;
        }

        historySweep.Request();
        foreach (var id in logicalDeviceIds)
        {
            await notifier.NotifyLogicalDeviceRemovedAsync(new LogicalDeviceRemovedEvent(id), cancellationToken);
        }

        await deviceAlerts.SyncDevicesAsync(logicalDeviceIds, cancellationToken);
    }
}
