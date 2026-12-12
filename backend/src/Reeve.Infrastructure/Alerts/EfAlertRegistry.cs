using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Alerts;

public sealed record AlertMaintenanceResult(int SnoozesExpired, int AlertsPurged);

public sealed class EfAlertRegistry(ReeveDbContext db, IAlertChangeNotifier changeNotifier) : IAlertRegistry
{
    private const int MaintenanceBatch = 500;
    private readonly List<AlertChange> changes = [];

    public async Task RaiseAsync(AlertRaiseRequest request, int countDelta = 1, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(countDelta, 1);
        var kind = AlertKindCatalog.All[request.Fingerprint.Kind];
        var hash = request.Fingerprint.Hash;
        try
        {
            await LockedAsync(hash, () => ApplyRaiseAsync(request, countDelta, kind, hash, cancellationToken), cancellationToken);
        }
        catch (DbUpdateException exception) when (request.Fingerprint.PluginInstanceId is not null &&
                                                  exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
        }
    }

    private async Task<bool> ApplyRaiseAsync(AlertRaiseRequest request, int countDelta, AlertKindDefinition kind, string hash, CancellationToken cancellationToken)
    {
        var row = await db.AlertRows.SingleOrDefaultAsync(x => x.Fingerprint == hash, cancellationToken);
        var current = row?.ToRecord();
        if (!AlertTransition.RaiseApplies(current, request.OnlyWhileOpen)) return false;
        var suppressions = await LoadSuppressionsAsync(hash, cancellationToken);
        var now = current is not null && current.LastSeenAtUtc > request.RaisedAtUtc ? current.LastSeenAtUtc : request.RaisedAtUtc;
        var next = AlertTransition.Raise(kind, request.Fingerprint, current, Guid.NewGuid(), request.Severity, request.Payload,
            countDelta, now, suppressions.Select(x => x.ToRecord()).ToList());
        row = Stage(row, next);
        if (AlertRules.VisiblyChanged(current, next)) changes.Add(new AlertChange(next.Id, next.Kind));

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
        LockedAsync(fingerprint, async () =>
        {
            var row = await db.AlertRows.SingleOrDefaultAsync(x => x.Fingerprint == fingerprint, cancellationToken);
            if (row is null) return false;
            var before = row.ToRecord();
            if (AlertTransition.WasSeenAfter(before, unlessSeenAfter)) return false;
            var after = AlertTransition.Clear(before, now, unlessSeenAfter);
            Stage(row, after);
            if (AlertRules.VisiblyChanged(before, after)) changes.Add(new AlertChange(after.Id, after.Kind));
            return true;
        }, cancellationToken);

    public Task<bool> ClearRollAsync(string fingerprint, Guid intentId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        LockedAsync(fingerprint, async () =>
        {
            var row = await db.AlertRows.SingleOrDefaultAsync(x => x.Fingerprint == fingerprint, cancellationToken);
            if (row is null || !string.Equals(row.Kind, "plugin.roll_incomplete", StringComparison.Ordinal)) return false;
            var before = row.ToRecord();
            if (!RollAlertMetadata.Matches(before.Payload.MetadataJson, intentId)) return false;
            var after = AlertTransition.Clear(before, now);
            Stage(row, after);
            if (AlertRules.VisiblyChanged(before, after)) changes.Add(new AlertChange(after.Id, after.Kind));
            return true;
        }, cancellationToken);

    public Task<bool> AcknowledgeAsync(string fingerprint, Guid userId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        LockedAsync(fingerprint, async () =>
        {
            var row = await db.AlertRows.SingleOrDefaultAsync(x => x.Fingerprint == fingerprint, cancellationToken);
            if (row is null) return false;
            var before = row.ToRecord();
            var after = AlertTransition.Acknowledge(before, userId, now);
            Stage(row, after);
            if (AlertRules.VisiblyChanged(before, after)) changes.Add(new AlertChange(after.Id, after.Kind));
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
                changes.Add(new AlertChange(row.Id, row.Kind));
            }

            return true;
        }, cancellationToken);

    public async Task<AlertMaintenanceResult> RunMaintenanceAsync(TimeSpan retention, DateTimeOffset now, CancellationToken cancellationToken = default)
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

        var cutoff = now - retention;
        var candidates = await db.AlertRows.AsNoTracking().Where(x => !x.Active && x.LastSeenAtUtc < cutoff)
            .OrderBy(x => x.LastSeenAtUtc).Select(x => new { x.Id, x.Fingerprint }).Take(MaintenanceBatch).ToListAsync(cancellationToken);
        var purged = 0;
        foreach (var candidate in candidates)
        {
            if (await LockedAsync(candidate.Fingerprint, () => PurgeAsync(candidate.Id, now, retention, cancellationToken), cancellationToken)) purged++;
        }

        return new AlertMaintenanceResult(snoozes, purged);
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
            changes.Add(new AlertChange(row.Id, row.Kind));
        }

        return true;
    }

    private async Task<bool> PurgeAsync(Guid id, DateTimeOffset now, TimeSpan retention, CancellationToken cancellationToken)
    {
        var row = await db.AlertRows.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (row is null || !AlertRules.ShouldPurge(row.Active, row.LastSeenAtUtc, now, retention)) return false;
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
            changes.Add(new AlertChange(alert.Id, alert.Kind));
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
        changes.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.AdvisoryXactLockAsync(AdvisoryLockKey.FromHashedText(fingerprint), cancellationToken: cancellationToken);
        db.ChangeTracker.Clear();
        var result = await work();
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        foreach (var change in changes.ToArray())
        {
            try { await changeNotifier.NotifyAsync(change, CancellationToken.None); }
            catch (Exception) { }
        }

        return result;
    }
}
