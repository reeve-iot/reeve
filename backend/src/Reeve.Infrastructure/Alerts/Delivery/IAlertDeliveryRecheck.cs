using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Alerts.Delivery;

public interface IAlertDeliveryRecheck
{
    Task<IReadOnlySet<long>> RowsToSkipAsync(IReadOnlyCollection<AlertDeliveryOutboxRow> rows, DateTimeOffset now,
        CancellationToken cancellationToken);
}

public sealed class EfAlertDeliveryRecheck(ReeveDbContext db) : IAlertDeliveryRecheck
{
    public async Task<IReadOnlySet<long>> RowsToSkipAsync(IReadOnlyCollection<AlertDeliveryOutboxRow> rows, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0) return new HashSet<long>();
        var alertIds = rows.Select(x => x.AlertId).Distinct().ToList();
        var fingerprints = rows.Select(x => x.Fingerprint).Distinct().ToList();
        var present = (await db.AlertRows.AsNoTracking().Where(x => alertIds.Contains(x.Id)).Select(x => x.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var suppressions = (await db.AlertSuppressions.AsNoTracking().Where(x => fingerprints.Contains(x.Fingerprint))
            .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(x => x.Fingerprint, x => x.ToRecord());
        var selected = (await AlertDeliverySettings.ReadAsync(db, cancellationToken)
            .ConfigureAwait(false)).SinkInstanceIds.ToHashSet();
        return rows.Where(row => !present.Contains(row.AlertId) || !selected.Contains(row.SinkInstanceId) ||
                AlertDelivery.SuppressedAt(row.Severity, suppressions[row.Fingerprint].ToList(), now))
            .Select(row => row.Id).ToHashSet();
    }
}
