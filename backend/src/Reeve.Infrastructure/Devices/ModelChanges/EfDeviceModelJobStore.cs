using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Npgsql;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class EfDeviceModelJobStore(ReeveDbContext db, IDeviceModelJobSignal signal, TimeProvider time) : IDeviceModelJobStore
{
    public async Task EnqueueRevalidateInTransactionAsync(Guid deviceId, Guid? modelEventId,
        IReadOnlySet<string>? changedKeys, CancellationToken cancellationToken)
    {
        if (changedKeys is { Count: 0 }) changedKeys = null;
        if (modelEventId is null)
        {
            var values = changedKeys?.ToArray();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO core.device_model_jobs
                    (id, kind, device_id, options, state, attempts, model_event_id, changed_keys, created_at, updated_at)
                VALUES
                    ({Guid.NewGuid()}, 'revalidate', {deviceId}, jsonb_build_object(), 'queued', 0, NULL, {values}, now(), now())
                ON CONFLICT (device_id) WHERE kind = 'revalidate' AND model_event_id IS NULL AND state = 'queued'
                DO UPDATE SET changed_keys = CASE
                    WHEN core.device_model_jobs.changed_keys IS NULL OR EXCLUDED.changed_keys IS NULL THEN NULL
                    ELSE ARRAY(SELECT DISTINCT value FROM unnest(core.device_model_jobs.changed_keys || EXCLUDED.changed_keys) AS keys(value) ORDER BY value)
                END,
                next_attempt_at = now(), updated_at = now()
                """, cancellationToken).ConfigureAwait(false);
            return;
        }
        db.DeviceModelJobs.Add(new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Revalidate, null,
            deviceId, "{}", null, modelEventId, changedKeys?.ToArray(), time.GetUtcNow()));
    }

    public async Task EnqueueSettleAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        await EnqueueSettleInTransactionAsync(deviceId, cancellationToken).ConfigureAwait(false);
        signal.Pulse();
    }

    public async Task EnqueueSettleInTransactionAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.device_model_jobs
                (id, kind, device_id, options, state, attempts, model_event_id, changed_keys, created_at, updated_at)
            VALUES (gen_random_uuid(), 'settle', {deviceId}, jsonb_build_object(), 'queued', 0, NULL, NULL, now(), now())
            ON CONFLICT (device_id) WHERE kind = 'settle' AND state = 'queued'
            DO UPDATE SET next_attempt_at = now(), updated_at = now()
            """, cancellationToken).ConfigureAwait(false);
    }

    public Task EnqueueCollapseInTransactionAsync(Guid sourceId, Guid deviceId, string options, CancellationToken cancellationToken)
    {
        db.DeviceModelJobs.Add(new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Collapse, sourceId, deviceId, options, null, null, null,
            time.GetUtcNow()));
        return Task.CompletedTask;
    }

    public async Task EnqueueRevalidateAsync(Guid deviceId, Guid? modelEventId, IReadOnlySet<string>? changedKeys,
        CancellationToken cancellationToken)
    {
        if (changedKeys is { Count: 0 }) changedKeys = null;
        if (modelEventId is { } eventId && await db.DeviceModelJobs.AnyAsync(j => j.Kind == DeviceModelJobKinds.Revalidate && j.ModelEventId == eventId, cancellationToken)) return;
        if (await TryMergeIntoQueuedPassthroughAsync(deviceId, modelEventId, changedKeys, cancellationToken).ConfigureAwait(false)) return;
        var job = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Revalidate, null, deviceId, "{}", null,
            modelEventId, changedKeys?.ToArray(), time.GetUtcNow());
        db.DeviceModelJobs.Add(job);
        try { await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); signal.Pulse(); }
        catch (DbUpdateException ex) when ((modelEventId is not null && IsUniqueViolation(ex, "ux_device_model_jobs_revalidate_event"))
            || (modelEventId is null && IsUniqueViolation(ex, "ux_device_model_jobs_passthrough_open_device")))
        {
            db.Entry(job).State = EntityState.Detached;
            if (modelEventId is null)
                await MergeOrRetryPassthroughAsync(deviceId, changedKeys, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> TryMergeIntoQueuedPassthroughAsync(Guid deviceId, Guid? modelEventId, IReadOnlySet<string>? changedKeys,
        CancellationToken cancellationToken)
    {
        if (modelEventId is null && await db.DeviceModelJobs.AnyAsync(j => j.DeviceId == deviceId && j.Kind == DeviceModelJobKinds.Revalidate
            && j.ModelEventId == null && j.State == DeviceModelJobStates.Queued, cancellationToken)
            && await MergeQueuedPassthroughAsync(deviceId, changedKeys?.ToArray(), cancellationToken).ConfigureAwait(false) > 0)
        {
            signal.Pulse();
            return true;
        }
        return false;
    }

    private async Task MergeOrRetryPassthroughAsync(Guid deviceId, IReadOnlySet<string>? changedKeys, CancellationToken cancellationToken)
    {
        if (await MergeQueuedPassthroughAsync(deviceId, changedKeys?.ToArray(), cancellationToken).ConfigureAwait(false) > 0)
            signal.Pulse();
        else
            await EnqueueRevalidateAsync(deviceId, null, changedKeys, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> MergeQueuedPassthroughAsync(Guid deviceId, string[]? incomingKeys, CancellationToken cancellationToken)
    {
        return await db.Database.ExecuteSqlAsync($"""
            UPDATE core.device_model_jobs
            SET changed_keys = CASE
                WHEN changed_keys IS NULL OR CAST({incomingKeys} AS text[]) IS NULL THEN NULL
                ELSE ARRAY(SELECT DISTINCT value FROM unnest(changed_keys || CAST({incomingKeys} AS text[])) AS keys(value) ORDER BY value)
            END,
            next_attempt_at = now(), updated_at = now()
            WHERE device_id = {deviceId} AND kind = 'revalidate' AND model_event_id IS NULL AND state = 'queued'
            """, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DeviceModelJob> EnqueueRedescribeAsync(Guid sourceId, Guid deviceId, string options, Guid requesterId,
        TimeSpan deadlineAfter, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadlineAfter, TimeSpan.Zero);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var existing = await OpenRedescribe(sourceId, cancellationToken).ConfigureAwait(false);
            if (existing is not null) return existing;
            var deadlineUtc = await db.Database.SqlQuery<DateTimeOffset>($"SELECT now() + {deadlineAfter.TotalSeconds} * interval '1 second' AS \"Value\"")
                .SingleAsync(cancellationToken).ConfigureAwait(false);
            var job = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Redescribe, sourceId, deviceId, options,
                requesterId, null, [], time.GetUtcNow(), deadlineUtc);
            db.DeviceModelJobs.Add(job);
            try { await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex, "ux_device_model_jobs_redescribe_open_source"))
            {
                db.Entry(job).State = EntityState.Detached;
                continue;
            }
            signal.Pulse();
            return job;
        }
        return await OpenRedescribe(sourceId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The redescribe uniqueness conflict has no open job.");
    }

    private Task<DeviceModelJob?> OpenRedescribe(Guid sourceId, CancellationToken cancellationToken)
        => db.DeviceModelJobs.FirstOrDefaultAsync(j => j.SourceId == sourceId && j.Kind == DeviceModelJobKinds.Redescribe
            && (j.State == DeviceModelJobStates.Queued || j.State == DeviceModelJobStates.Running), cancellationToken);

    public async Task<DeviceModelJob?> TryClaimAsync(string workerId, TimeSpan lease,
        CancellationToken cancellationToken)
    {
        var leaseSeconds = lease.TotalSeconds;
        var rows = await db.DeviceModelJobs.FromSql($"""
            WITH candidate AS (
                SELECT id FROM core.device_model_jobs
                WHERE (state = 'queued' AND (next_attempt_at IS NULL OR next_attempt_at <= now()))
                   OR (state = 'running' AND lease_until <= now())
                ORDER BY created_at
                FOR UPDATE SKIP LOCKED LIMIT 1
            )
            UPDATE core.device_model_jobs AS job
            SET state = 'running', claimed_by = {workerId}, lease_until = now() + ({leaseSeconds} * interval '1 second'),
                attempts = attempts + 1, updated_at = now()
            FROM candidate WHERE job.id = candidate.id
            RETURNING job.*
            """).AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.FirstOrDefault();
    }

    public Task<int> FailExpiredRedescribeAsync(CancellationToken cancellationToken)
        => db.DeviceModelJobs
            .Where(j => j.Kind == DeviceModelJobKinds.Redescribe
                && (j.State == DeviceModelJobStates.Queued || j.State == DeviceModelJobStates.Running)
                && j.Attempts > 0 && j.ResultReason != null && j.DeadlineUtc < DateTimeOffset.UtcNow)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, DeviceModelJobStates.Failed)
                .SetProperty(j => j.ResultReason, j => j.ResultReason ?? "no-owner")
                .SetProperty(j => j.ClaimedBy, (string?)null)
                .SetProperty(j => j.LeaseUntilUtc, (DateTimeOffset?)null)
                .SetProperty(j => j.UpdatedAtUtc, j => DateTimeOffset.UtcNow), cancellationToken);

    public Task<int> RecoverOnStartupAsync(string workerPrefix, bool clustered, CancellationToken cancellationToken)
        => db.DeviceModelJobs
            .Where(j => j.State == DeviceModelJobStates.Running
                && (j.LeaseUntilUtc <= DateTimeOffset.UtcNow || (!clustered && j.ClaimedBy!.StartsWith(workerPrefix))))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.LeaseUntilUtc, j => DateTimeOffset.UtcNow)
                .SetProperty(j => j.ClaimedBy, (string?)null)
                .SetProperty(j => j.UpdatedAtUtc, j => DateTimeOffset.UtcNow), cancellationToken);

    public async Task<TimeSpan?> GetNextWakeDelayAsync(CancellationToken cancellationToken)
    {
        var seconds = await db.DeviceModelJobs
            .Where(j => j.State == DeviceModelJobStates.Queued || j.State == DeviceModelJobStates.Running)
            .GroupBy(_ => 1)
            .Select(g => (double?)(g.Min(j =>
                j.State == DeviceModelJobStates.Queued && j.Kind == DeviceModelJobKinds.Redescribe && j.Attempts > 0 && j.ResultReason != null && j.DeadlineUtc != null
                    ? EF.Functions.Least(j.NextAttemptAtUtc ?? DateTimeOffset.UtcNow, j.DeadlineUtc.Value)
                : j.State == DeviceModelJobStates.Queued ? j.NextAttemptAtUtc ?? DateTimeOffset.UtcNow
                : j.Kind == DeviceModelJobKinds.Redescribe && j.Attempts > 0 && j.ResultReason != null && j.DeadlineUtc != null
                    ? EF.Functions.Least(j.LeaseUntilUtc!.Value, j.DeadlineUtc.Value)
                : j.LeaseUntilUtc) - DateTimeOffset.UtcNow)!.Value.TotalSeconds)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return ToWakeDelay(seconds);
    }

    private static TimeSpan? ToWakeDelay(double? seconds) => seconds is null ? null : TimeSpan.FromSeconds(Math.Max(1, seconds.Value));

    private static Expression<Func<DeviceModelJob, bool>> HeldBy(Guid jobId, string workerId)
        => j => j.Id == jobId && j.State == DeviceModelJobStates.Running && j.ClaimedBy == workerId
            && j.LeaseUntilUtc > DateTimeOffset.UtcNow;

    public async Task<bool> RenewLeaseAsync(Guid jobId, string workerId, TimeSpan lease,
        CancellationToken cancellationToken)
        => await db.DeviceModelJobs.Where(HeldBy(jobId, workerId)).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.LeaseUntilUtc, j => DateTimeOffset.UtcNow + lease)
            .SetProperty(j => j.UpdatedAtUtc, j => DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false) == 1;

    public async Task<bool> TryCompleteAsync(Guid jobId, string workerId, string state, string? reason, Guid? modelEventId, CancellationToken cancellationToken)
    {
        if (modelEventId is null)
            return await db.DeviceModelJobs.Where(HeldBy(jobId, workerId)).ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, state)
                .SetProperty(j => j.ResultReason, reason)
                .SetProperty(j => j.ClaimedBy, (string?)null)
                .SetProperty(j => j.LeaseUntilUtc, (DateTimeOffset?)null)
                .SetProperty(j => j.UpdatedAtUtc, j => DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false) == 1;
        return await db.DeviceModelJobs.Where(HeldBy(jobId, workerId)).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.State, state)
            .SetProperty(j => j.ResultReason, reason)
            .SetProperty(j => j.ModelEventId, modelEventId)
            .SetProperty(j => j.ClaimedBy, (string?)null)
            .SetProperty(j => j.LeaseUntilUtc, (DateTimeOffset?)null)
            .SetProperty(j => j.UpdatedAtUtc, j => DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false) == 1;
    }

    public async Task<bool> TryCompleteRedescribeAsync(Guid jobId, string state, string? reason,
        Guid? modelEventId, CancellationToken cancellationToken)
        => await db.DeviceModelJobs
            .Where(j => j.Id == jobId && j.Kind == DeviceModelJobKinds.Redescribe
                && (j.State == DeviceModelJobStates.Queued || j.State == DeviceModelJobStates.Running))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, state)
                .SetProperty(j => j.ResultReason, reason)
                .SetProperty(j => j.ModelEventId, modelEventId)
                .SetProperty(j => j.ClaimedBy, (string?)null)
                .SetProperty(j => j.LeaseUntilUtc, (DateTimeOffset?)null)
                .SetProperty(j => j.UpdatedAtUtc, j => DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false) == 1;

    public async Task<bool> SetRedescribeRetryReasonAsync(Guid jobId, string workerId, string reason, CancellationToken cancellationToken)
        => await db.DeviceModelJobs.Where(HeldBy(jobId, workerId)).Where(j => j.Kind == DeviceModelJobKinds.Redescribe).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.ResultReason, reason)
            .SetProperty(j => j.UpdatedAtUtc, j => DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false) == 1;

    public async Task<DeviceModelJobRetryOutcome> ScheduleRetryAsync(Guid jobId, string workerId, TimeSpan delay, CancellationToken cancellationToken)
    {
        var delaySeconds = Math.Max(0, delay.TotalSeconds);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var states = await db.Database.SqlQuery<string>($"""
                    WITH mine AS (
                        SELECT id, kind, device_id, model_event_id, changed_keys FROM core.device_model_jobs
                        WHERE id = {jobId} AND state = 'running' AND claimed_by = {workerId} AND lease_until > now()
                        FOR UPDATE
                    ), folded AS (
                        UPDATE core.device_model_jobs AS sibling
                        SET changed_keys = CASE
                                WHEN sibling.changed_keys IS NULL OR mine.changed_keys IS NULL THEN NULL
                                ELSE ARRAY(SELECT DISTINCT value FROM unnest(sibling.changed_keys || mine.changed_keys) AS keys(value) ORDER BY value)
                            END,
                            next_attempt_at = now(), updated_at = now()
                        FROM mine
                        WHERE mine.kind IN ('revalidate', 'settle') AND mine.model_event_id IS NULL
                          AND sibling.id <> mine.id AND sibling.device_id = mine.device_id AND sibling.kind = mine.kind
                          AND sibling.model_event_id IS NULL AND sibling.state = 'queued'
                        RETURNING sibling.id
                    )
                    UPDATE core.device_model_jobs AS job
                    SET state = CASE WHEN EXISTS (SELECT 1 FROM folded) THEN 'done' ELSE 'queued' END,
                        result_reason = CASE WHEN EXISTS (SELECT 1 FROM folded) THEN 'merged' ELSE job.result_reason END,
                        claimed_by = NULL, lease_until = NULL,
                        next_attempt_at = CASE WHEN EXISTS (SELECT 1 FROM folded) THEN job.next_attempt_at ELSE now() + ({delaySeconds} * interval '1 second') END,
                        updated_at = now()
                    FROM mine WHERE job.id = mine.id
                    RETURNING job.state AS "Value"
                    """).ToListAsync(cancellationToken).ConfigureAwait(false);
                return states.Count == 0 ? DeviceModelJobRetryOutcome.NotOwned
                    : states[0] == DeviceModelJobStates.Done ? DeviceModelJobRetryOutcome.Merged : DeviceModelJobRetryOutcome.Requeued;
            }
            catch (Exception ex) when (attempt < 2 && IsQueuedSlotViolation(ex)) { }
        }
    }

    public async Task<bool> ReleaseClaimAsync(Guid jobId, string workerId, CancellationToken cancellationToken)
        => await db.DeviceModelJobs
            .Where(j => j.Id == jobId && j.State == DeviceModelJobStates.Running && j.ClaimedBy == workerId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.LeaseUntilUtc, j => DateTimeOffset.UtcNow)
                .SetProperty(j => j.ClaimedBy, (string?)null)
                .SetProperty(j => j.UpdatedAtUtc, j => DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false) == 1;

    public async Task<int> DeleteExpiredAsync(TimeSpan retention, CancellationToken cancellationToken)
    {
        const int batchSize = 500;
        var jobs = await db.DeviceModelJobs
            .Where(job => db.DeviceModelJobs
                .Where(j => (j.State == DeviceModelJobStates.Done || j.State == DeviceModelJobStates.Applied
                        || j.State == DeviceModelJobStates.Unchanged || j.State == DeviceModelJobStates.Failed)
                    && j.UpdatedAtUtc < DateTimeOffset.UtcNow - retention)
                .OrderBy(j => j.UpdatedAtUtc).Take(batchSize).Select(j => j.Id).Contains(job.Id))
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        var events = await db.DeviceModelEvents
            .Where(ev => db.DeviceModelEvents
                .Where(e => e.CreatedAtUtc < DateTimeOffset.UtcNow - retention
                    && !db.DeviceModelJobs.Any(j => j.ModelEventId == e.Id
                        && (j.State == DeviceModelJobStates.Queued || j.State == DeviceModelJobStates.Running)))
                .OrderBy(e => e.CreatedAtUtc).Take(batchSize).Select(e => e.Id).Contains(ev.Id))
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        return jobs + events;
    }

    public async Task<DeviceModelJobRead?> ReadWithRevalidationAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var job = await db.DeviceModelJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false);
        if (job is null) return null;
        var paired = job.ModelEventId is null ? null : await db.DeviceModelJobs.AsNoTracking()
            .SingleOrDefaultAsync(j => j.Kind == DeviceModelJobKinds.Revalidate && j.ModelEventId == job.ModelEventId, cancellationToken).ConfigureAwait(false);
        return new DeviceModelJobRead(job, paired);
    }

    private static bool IsQueuedSlotViolation(Exception ex)
        => (ex as PostgresException ?? ex.InnerException as PostgresException) is { SqlState: "23505" } pg
            && pg.ConstraintName is "ux_device_model_jobs_passthrough_open_device" or "ux_device_model_jobs_settle_open_device";

    private static bool IsUniqueViolation(DbUpdateException ex, string constraint)
        => ex.InnerException is PostgresException { SqlState: "23505" } pg && pg.ConstraintName == constraint;
}
