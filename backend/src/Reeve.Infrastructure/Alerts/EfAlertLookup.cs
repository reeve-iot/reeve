using Microsoft.EntityFrameworkCore;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Alerts;

public sealed class EfAlertLookup(ReeveDbContext db) : IAlertLookup
{
    public async Task<AlertRecord?> FindAsync(string fingerprint, CancellationToken cancellationToken = default) =>
        (await db.AlertRows.AsNoTracking().SingleOrDefaultAsync(x => x.Fingerprint == fingerprint, cancellationToken))?.ToRecord();

    public async Task<AlertRecord?> FindAsync(Guid alertId, CancellationToken cancellationToken = default) =>
        (await db.AlertRows.AsNoTracking().SingleOrDefaultAsync(x => x.Id == alertId, cancellationToken))?.ToRecord();
}
