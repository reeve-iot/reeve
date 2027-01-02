using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Administration;
using Reeve.Infrastructure.BusinessEvents;

namespace Reeve.Infrastructure.Locations;

internal sealed class RemovedUserGeofenceSignals : IFollow<UserRemoved>
{
    public Task HandleAsync(UserRemoved happened, IEventContext context, CancellationToken ct) =>
        context.Database.UserGeofenceSignals
            .Where(row => row.UserId == happened.UserId || happened.GeofenceIds.Contains(row.GeofenceId))
            .ExecuteDeleteAsync(ct);
}
