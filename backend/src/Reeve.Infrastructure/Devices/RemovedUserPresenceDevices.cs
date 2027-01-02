using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Administration;
using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.Devices;

internal sealed class RemovedUserPresenceDevices(IDeviceModelGate modelGate, IBusinessEvents events)
    : IFollow<UserRemoved>
{
    public async Task HandleAsync(UserRemoved happened, IEventContext context, CancellationToken ct)
    {
        var db = context.Database;
        var ids = await db.UserPresenceDevices
            .Where(reporter => reporter.UserId == happened.UserId)
            .Select(reporter => reporter.LogicalDeviceId)
            .ToListAsync(ct);
        if (ids.Count == 0) return;
        await modelGate.LockForModelChangeAsync([], ids, ct);
        var devices = await db.LogicalDevices
            .Include(device => device.Sources)
            .Where(device => ids.Contains(device.Id))
            .ToListAsync(ct);
        await LogicalDeviceRemoval.RemoveAsync(db, events, devices, ct);
    }
}
