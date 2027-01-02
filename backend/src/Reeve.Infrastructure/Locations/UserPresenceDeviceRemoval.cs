using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices;
using Reeve.Application.Locations;
using Reeve.Application.Utility;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Locations;

public sealed class UserPresenceDeviceRemoval(ReeveDbContext dbContext) : IUserPresenceDeviceRemoval
{
    public async Task EnsureRemovableAsync(Guid userId, CancellationToken cancellationToken)
    {
        var owned = dbContext.UserPresenceDevices
            .Where(reporter => reporter.UserId == userId)
            .Select(reporter => reporter.LogicalDeviceId);
        var ids = await owned.ToListAsync(cancellationToken);
        if (ids.Count == 0)
        {
            return;
        }

        var meters = await LogicalDeviceRemoval.MetersReadingFromAsync(dbContext, owned, cancellationToken);
        if (meters.Count > 0)
        {
            throw new LogicalDeviceRemoveRejectedException(ids[0], MeterSourceRefusal.Explain("The user", "their presence device", meters));
        }
    }
}
