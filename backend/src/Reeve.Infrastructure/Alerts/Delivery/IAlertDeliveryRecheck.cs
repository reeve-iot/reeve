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
        var skip = await AlertRowsToSkipAsync([.. rows.Where(row => row.AlertId is not null)], now, cancellationToken).ConfigureAwait(false);
        skip.UnionWith(await UserRowsToSkipAsync([.. rows.Where(row => row.UserNotificationId is not null)], cancellationToken).ConfigureAwait(false));
        return skip;
    }

    private async Task<IEnumerable<long>> UserRowsToSkipAsync(IReadOnlyCollection<AlertDeliveryOutboxRow> rows, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return [];
        var sinkIds = rows.Select(row => row.SinkInstanceId).Distinct().ToList();
        var enabled = (await db.PluginInstances.AsNoTracking().Where(instance => sinkIds.Contains(instance.Id) && instance.IsEnabled)
            .Select(instance => instance.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        return rows.Where(row => !enabled.Contains(row.SinkInstanceId)).Select(row => row.Id);
    }

    private async Task<HashSet<long>> AlertRowsToSkipAsync(IReadOnlyCollection<AlertDeliveryOutboxRow> rows, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return [];
        var alertIds = rows.Select(x => x.AlertId!.Value).Distinct().ToList();
        var fingerprints = rows.Select(x => x.Fingerprint!).Distinct().ToList();
        var present = (await db.AlertRows.AsNoTracking().Where(x => alertIds.Contains(x.Id)).Select(x => x.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var suppressions = (await db.AlertSuppressions.AsNoTracking().Where(x => fingerprints.Contains(x.Fingerprint))
            .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(x => x.Fingerprint, x => x.ToRecord());
        var selected = (await AlertDeliverySettings.ReadAsync(db, cancellationToken)
            .ConfigureAwait(false)).SinkInstanceIds.ToHashSet();
        return rows.Where(row => !present.Contains(row.AlertId!.Value) || !selected.Contains(row.SinkInstanceId) ||
                AlertDelivery.SuppressedAt(row.Severity!.Value, suppressions[row.Fingerprint!].ToList(), now))
            .Select(row => row.Id).ToHashSet();
    }
}
