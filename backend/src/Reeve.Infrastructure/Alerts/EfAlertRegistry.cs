using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Alerts;

public sealed class EfAlertRegistry(ReeveDbContext db) : IAlertRegistry
{
    private const int MaintenanceBatch = 500;

    public async Task RaiseAsync(AlertRaiseRequest request, int countDelta = 1, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(countDelta, 1);
        var kind = AlertKindCatalog.All[request.Fingerprint.Kind];
        var hash = request.Fingerprint.Hash;
        try
        {
            await LockedAsync(hash, () => ApplyRaiseAsync(request, countDelta, kind, hash, false, cancellationToken), cancellationToken);
        }
        catch (DbUpdateException exception) when (request.Fingerprint.PluginInstanceId is not null &&
                                                  exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
        }
    }

    internal static bool IsUnchanged(AlertRecord? current, AlertRaiseRequest request) =>
        current is { State: AlertState.Open, Active: true }
        && current.Severity == request.Severity
        && current.Payload.Message == request.Payload.Message
        && AlertRules.SameDocument(current.Payload.MetadataJson, request.Payload.MetadataJson);

    private async Task<bool> ApplyRaiseAsync(AlertRaiseRequest request, int countDelta, AlertKindDefinition kind, string hash,
        bool skipUnchanged, CancellationToken cancellationToken)
    {
        var row = await db.AlertRows.SingleOrDefaultAsync(x => x.Fingerprint == hash, cancellationToken);
        var current = row?.ToRecord();
        if (!AlertTransition.RaiseApplies(current, request.OnlyWhileOpen) || (skipUnchanged && IsUnchanged(current, request))) return false;
        var suppressions = await LoadSuppressionsAsync(hash, cancellationToken);
        var now = current is not null && current.LastSeenAtUtc > request.RaisedAtUtc ? current.LastSeenAtUtc : request.RaisedAtUtc;
        var next = AlertTransition.Raise(kind, request.Fingerprint, current, Guid.NewGuid(), request.Severity, request.Payload,
            countDelta, now, suppressions.Select(x => x.ToRecord()).ToList());
        row = Stage(row, next);

        var mark = row.DeliveredOccurrence.HasValue && row.DeliveredSeverity.HasValue
            ? new AlertDeliveryMark(row.DeliveredOccurrence.Value, row.DeliveredSeverity.Value)
            : null;
        if (request.Continues is { Count: > 0 } continues)
        {
            var continued = await LoadContinuedAsync(continues, cancellationToken);
            if (AlertDelivery.Continuing(next, mark, continued) is { } carried && carried != mark)
            {
                mark = carried;
                row.DeliveredOccurrence = carried.Occurrence;
                row.DeliveredSeverity = carried.Severity;
            }
        }
        var candidate = AlertDelivery.Candidate(current, next, mark, suppressions.Select(x => x.ToRecord()).ToList(), now);
        if (candidate.HasValue) await EnqueueDeliveryAsync(request, row, next, candidate.Value, cancellationToken);

        return true;
    }

    private async Task EnqueueDeliveryAsync(AlertRaiseRequest request, AlertRow row, AlertRecord next, IssueSeverity candidate, CancellationToken cancellationToken)
    {
        var settings = await AlertDeliverySettings.ReadAsync(db, cancellationToken);
        if (AlertDelivery.Admits(settings.MinSeverity, settings.SinkInstanceIds.Count, candidate))
        {
            await AlertDeliveryOutboxWriter.EnqueueAsync(db, row, next, candidate, request.PluginAuthored, settings.SinkInstanceIds, cancellationToken);
        }
    }

    private async Task<List<ContinuedAlert>> LoadContinuedAsync(IReadOnlyCollection<string> fingerprints, CancellationToken cancellationToken)
    {
        var wanted = fingerprints.ToArray();
        var rows = await db.AlertRows.AsNoTracking().Where(x => wanted.Contains(x.Fingerprint))
            .Select(x => new { x.State, x.Occurrence, x.Severity, x.DeliveredOccurrence, x.DeliveredSeverity })
            .ToListAsync(cancellationToken);
        return rows.Select(x => new ContinuedAlert(x.State, x.Occurrence, x.Severity,
            x.DeliveredOccurrence is { } occurrence && x.DeliveredSeverity is { } severity ? new AlertDeliveryMark(occurrence, severity) : null)).ToList();
    }

    public Task<bool> ClearAsync(string fingerprint, DateTimeOffset now, DateTimeOffset? unlessSeenAfter = null,
        CancellationToken cancellationToken = default) =>
        LockedAsync(fingerprint, async () => await ClearRowsAsync([fingerprint], now, unlessSeenAfter, cancellationToken) > 0,
            cancellationToken);

    internal async Task ClearWithinAsync(IReadOnlyCollection<string> fingerprints, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Alerts are cleared within a transaction of the caller only while it is open.");
        }

        await db.SaveChangesAsync(cancellationToken);
        var wanted = fingerprints.ToArray();
        var known = await db.AlertRows.Where(x => wanted.Contains(x.Fingerprint)).Select(x => x.Fingerprint)
            .ToListAsync(cancellationToken);
        if (known.Count == 0)
        {
            return;
        }

        var ordered = known.Order(StringComparer.Ordinal).ToArray();
        await HeldAsync(ordered, () => ClearRowsAsync(ordered, now, null, cancellationToken), cancellationToken);
    }

    internal async Task SettleWithinAsync(IReadOnlyCollection<AlertRaiseRequest> raises, IReadOnlyCollection<string> clears,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Alerts are settled within a transaction of the caller only while it is open.");
        }

        await db.SaveChangesAsync(cancellationToken);
        var raised = raises.Select(request => request.Fingerprint.Hash).ToHashSet(StringComparer.Ordinal);
        var wanted = clears.ToArray();
        var known = wanted.Length == 0
            ? []
            : await db.AlertRows.Where(x => wanted.Contains(x.Fingerprint)).Select(x => x.Fingerprint).ToListAsync(cancellationToken);
        var cleared = wanted.Where(fingerprint => known.Contains(fingerprint) || raised.Contains(fingerprint))
            .Distinct().ToArray();
        var locked = raised.Union(cleared).Order(StringComparer.Ordinal).ToArray();
        if (locked.Length == 0)
        {
            return;
        }

        await HeldAsync(locked, async () =>
        {
            foreach (var request in raises)
            {
                var kind = AlertKindCatalog.All[request.Fingerprint.Kind];
                await ApplyRaiseAsync(request, 1, kind, request.Fingerprint.Hash, true, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }

            return cleared.Length == 0 ? 0 : await ClearRowsAsync(cleared, now, null, cancellationToken);
        }, cancellationToken);
    }

    private async Task<int> ClearRowsAsync(string[] fingerprints, DateTimeOffset now, DateTimeOffset? unlessSeenAfter,
        CancellationToken cancellationToken)
    {
        var rows = await db.AlertRows.Where(x => fingerprints.Contains(x.Fingerprint)).ToListAsync(cancellationToken);
        var cleared = 0;
        foreach (var row in rows)
        {
            var before = row.ToRecord();
            if (AlertTransition.WasSeenAfter(before, unlessSeenAfter)) continue;
            var after = AlertTransition.Clear(before, now, unlessSeenAfter);
            Stage(row, after);
            cleared++;
        }

        return cleared;
    }

    public Task<bool> AcknowledgeAsync(string fingerprint, Guid userId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        LockedAsync(fingerprint, async () =>
        {
            var row = await db.AlertRows.SingleOrDefaultAsync(x => x.Fingerprint == fingerprint, cancellationToken);
            if (row is null) return false;
            var before = row.ToRecord();
            var after = AlertTransition.Acknowledge(before, userId, now);
            Stage(row, after);
            return true;
        }, cancellationToken);

    public Task<bool> SnoozeAsync(string fingerprint, TimeSpan duration, Guid? userId, string? note, DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        SuppressAsync(fingerprint, AlertSuppressionMode.Snoozed,
            (alert, existing) => AlertTransition.Snooze(alert, duration, existing, userId, note, now), now, cancellationToken);

    public Task<bool> SilenceAsync(string fingerprint, Guid? userId, string? note, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        SuppressAsync(fingerprint, AlertSuppressionMode.Silenced,
            (alert, existing) => AlertTransition.Silence(alert, existing, userId, note, now), now, cancellationToken);

    public Task<bool> RemoveSuppressionAsync(string fingerprint, AlertSuppressionMode mode, DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        LockedAsync(fingerprint, async () =>
        {
            var before = await LoadSuppressionsAsync(fingerprint, cancellationToken);
            var removed = before.SingleOrDefault(x => x.Mode == mode);
            if (removed is null) return false;
            var row = await db.AlertRows.SingleOrDefaultAsync(x => x.Fingerprint == fingerprint, cancellationToken);
            db.AlertSuppressions.Remove(removed);
            if (row is not null)
            {
                var after = before.Where(x => x.Mode != mode).Select(x => x.ToRecord()).ToList();
                Stage(row, AlertTransition.ApplySuppressionChange(row.ToRecord(), before.Select(x => x.ToRecord()).ToList(), after, now));
            }

            return true;
        }, cancellationToken);

    public async Task<int> ExpireSnoozesAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        db.ChangeTracker.Clear();
        var expired = await db.AlertSuppressions.AsNoTracking()
            .Where(x => x.Mode == AlertSuppressionMode.Snoozed && x.UntilUtc <= now)
            .OrderBy(x => x.UntilUtc).Select(x => x.Fingerprint).Take(MaintenanceBatch).ToListAsync(cancellationToken);
        var snoozes = 0;
        foreach (var fingerprint in expired)
        {
            if (await LockedAsync(fingerprint, () => ExpireSnoozeAsync(fingerprint, now, cancellationToken), cancellationToken)) snoozes++;
        }

        return snoozes;
    }

    public async Task<int> PurgeAsync(TimeSpan retention, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        db.ChangeTracker.Clear();
        var cutoff = now - retention;
        var purged = 0;
        int found, removed;
        do
        {
            var candidates = await db.AlertRows.AsNoTracking().Where(x => !x.Active && x.LastSeenAtUtc < cutoff && (x.ResolvedAtUtc == null || x.ResolvedAtUtc < cutoff))
                .OrderBy(x => x.LastSeenAtUtc).Select(x => new { x.Id, x.Fingerprint }).Take(MaintenanceBatch).ToListAsync(cancellationToken);
            found = candidates.Count;
            removed = 0;
            foreach (var candidate in candidates)
            {
                if (await LockedAsync(candidate.Fingerprint, () => PurgeRowAsync(candidate.Id, now, retention, cancellationToken), cancellationToken)) removed++;
            }

            purged += removed;
        }
        while (found == MaintenanceBatch && removed > 0);

        return purged;
    }

    private async Task<bool> ExpireSnoozeAsync(string fingerprint, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var all = await LoadSuppressionsAsync(fingerprint, cancellationToken);
        var snooze = all.SingleOrDefault(x => x.Mode == AlertSuppressionMode.Snoozed && x.UntilUtc <= now);
        if (snooze is null) return false;
        var row = await db.AlertRows.SingleOrDefaultAsync(x => x.Fingerprint == fingerprint, cancellationToken);
        var expired = snooze.ToRecord();
        var remaining = all.Where(x => x.Mode != AlertSuppressionMode.Snoozed).Select(x => x.ToRecord()).ToList();
        db.AlertSuppressions.Remove(snooze);
        if (row is not null)
        {
            Stage(row, AlertTransition.SnoozeExpired(row.ToRecord(), expired, remaining, now));
        }

        return true;
    }

    private async Task<bool> PurgeRowAsync(Guid id, DateTimeOffset now, TimeSpan retention, CancellationToken cancellationToken)
    {
        var row = await db.AlertRows.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null || !AlertRules.ShouldPurge(row.Active, row.LastSeenAtUtc, row.ResolvedAtUtc, now, retention)) return false;
        db.AlertRows.Remove(row);
        return true;
    }

    private Task<bool> SuppressAsync(string fingerprint, AlertSuppressionMode mode,
        Func<AlertRecord, AlertSuppression?, AlertSuppression> create, DateTimeOffset now, CancellationToken cancellationToken) =>
        LockedAsync(fingerprint, async () =>
        {
            var row = await db.AlertRows.SingleOrDefaultAsync(x => x.Fingerprint == fingerprint, cancellationToken);
            if (row is null) return false;
            var before = await LoadSuppressionsAsync(fingerprint, cancellationToken);
            var existing = before.SingleOrDefault(x => x.Mode == mode);
            var alert = row.ToRecord();
            var created = create(alert, existing?.ToRecord());
            if (existing is null)
            {
                var added = new AlertSuppressionRow();
                added.CopyFrom(created);
                db.AlertSuppressions.Add(added);
            }
            else existing.CopyFrom(created);

            var after = before.Where(x => x.Mode != mode).Select(x => x.ToRecord()).Append(created).ToList();
            Stage(row, AlertTransition.ApplySuppressionChange(alert, before.Select(x => x.ToRecord()).ToList(), after, now));
            return true;
        }, cancellationToken);

    private Task<List<AlertSuppressionRow>> LoadSuppressionsAsync(string fingerprint, CancellationToken cancellationToken) =>
        db.AlertSuppressions.Where(x => x.Fingerprint == fingerprint).ToListAsync(cancellationToken);

    private AlertRow Stage(AlertRow? row, AlertRecord record)
    {
        if (row is null)
        {
            row = record.ToRow();
            db.AlertRows.Add(row);
        }
        else row.CopyFrom(record);
        return row;
    }

    private async Task<T> LockedAsync<T>(string fingerprint, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var result = await HeldAsync([fingerprint], work, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<T> HeldAsync<T>(string[] fingerprints, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        foreach (var fingerprint in fingerprints)
        {
            await db.Database.AdvisoryXactLockAsync(AdvisoryLockKey.FromHashedText(fingerprint), cancellationToken: cancellationToken);
        }

        db.ChangeTracker.Clear();
        var result = await work();
        await db.SaveChangesAsync(cancellationToken);
        return result;
    }
}
