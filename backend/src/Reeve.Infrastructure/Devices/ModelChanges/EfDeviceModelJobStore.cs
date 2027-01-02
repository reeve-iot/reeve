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
    internal const int ExpiredBatchSize = 500;

    public Task EnqueueCollapseInTransactionAsync(Guid sourceId, Guid deviceId, string options, CancellationToken cancellationToken)
    {
        db.DeviceModelJobs.Add(new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Collapse, sourceId, deviceId, options, null, null,
            time.GetUtcNow()));
        return Task.CompletedTask;
    }

    public async Task<DeviceModelJob> EnqueueRedescribeAsync(Guid sourceId, Guid deviceId, string options, Guid requesterId,
        TimeSpan deadlineAfter, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadlineAfter, TimeSpan.Zero);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var existing = await OpenRedescribe(sourceId, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                signal.Pulse();
                return existing;
            }

            var deadlineUtc = await db.Database.SqlQuery<DateTimeOffset>($"SELECT now() + {deadlineAfter.TotalSeconds} * interval '1 second' AS \"Value\"")
                .SingleAsync(cancellationToken).ConfigureAwait(false);
            var job = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Redescribe, sourceId, deviceId, options,
                requesterId, null, time.GetUtcNow(), deadlineUtc);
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

    public async Task<DeviceModelJob?> TryClaimAsync(IReadOnlyCollection<string> kinds, CancellationToken cancellationToken)
    {
        var wanted = kinds.ToArray();
        var rows = await db.DeviceModelJobs.FromSql($"""
            WITH candidate AS (
                SELECT id, state FROM core.device_model_jobs
                WHERE kind = ANY({wanted})
                  AND ((state = 'queued' AND (next_attempt_at IS NULL OR next_attempt_at <= now()))
                       OR state = 'running')
                ORDER BY created_at
                FOR UPDATE SKIP LOCKED LIMIT 1
            )
            UPDATE core.device_model_jobs AS job
            SET state = 'running', attempts = attempts + 1, updated_at = now(),
                result_reason = CASE
                    WHEN job.kind <> 'collapse' THEN job.result_reason
                    WHEN candidate.state = 'running' THEN {CollapseStuckAlerts.Interrupted}
                END
            FROM candidate WHERE job.id = candidate.id
            RETURNING job.*
            """).AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.FirstOrDefault();
    }

    public Task<TimeSpan?> NextAttemptInAsync(IReadOnlyCollection<string> kinds, CancellationToken cancellationToken)
    {
        var wanted = kinds.ToArray();
        return db.Database.SqlQuery<TimeSpan?>($"""
            SELECT min(coalesce(next_attempt_at, now())) - now() AS "Value" FROM core.device_model_jobs
            WHERE kind = ANY({wanted}) AND state = 'queued'
            """).SingleAsync(cancellationToken);
    }

    public Task<int> FailExpiredRedescribeAsync(CancellationToken cancellationToken)
        => db.DeviceModelJobs
            .Where(j => j.Kind == DeviceModelJobKinds.Redescribe && j.State == DeviceModelJobStates.Queued
                && j.Attempts > 0 && j.ResultReason != null && j.DeadlineUtc < DateTimeOffset.UtcNow)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, DeviceModelJobStates.Failed)
                .SetProperty(j => j.ResultReason, j => j.ResultReason ?? "no-owner")
                .SetProperty(j => j.UpdatedAtUtc, j => DateTimeOffset.UtcNow), cancellationToken);

    private static Expression<Func<DeviceModelJob, bool>> Running(Guid jobId, int attempt)
        => j => j.Id == jobId && j.State == DeviceModelJobStates.Running && j.Attempts == attempt;

    public async Task<bool> TryCompleteAsync(Guid jobId, int attempt, string state, string? reason, Guid? modelEventId, CancellationToken cancellationToken)
    {
        if (modelEventId is null)
            return await db.DeviceModelJobs.Where(Running(jobId, attempt)).ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, state)
                .SetProperty(j => j.ResultReason, reason)
                .SetProperty(j => j.UpdatedAtUtc, j => DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false) == 1;
        return await db.DeviceModelJobs.Where(Running(jobId, attempt)).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.State, state)
            .SetProperty(j => j.ResultReason, reason)
            .SetProperty(j => j.ModelEventId, modelEventId)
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
                .SetProperty(j => j.UpdatedAtUtc, j => DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false) == 1;

    public async Task<bool> SetRedescribeRetryReasonAsync(Guid jobId, int attempt, string reason, CancellationToken cancellationToken)
        => await db.DeviceModelJobs.Where(Running(jobId, attempt)).Where(j => j.Kind == DeviceModelJobKinds.Redescribe).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.ResultReason, reason)
            .SetProperty(j => j.UpdatedAtUtc, j => DateTimeOffset.UtcNow), cancellationToken).ConfigureAwait(false) == 1;

    public async Task<DeviceModelJobRetryOutcome> ScheduleRetryAsync(Guid jobId, int attempt, TimeSpan delay, CancellationToken cancellationToken)
    {
        var delaySeconds = Math.Max(0, delay.TotalSeconds);
        var requeued = await db.Database.ExecuteSqlAsync($"""
            UPDATE core.device_model_jobs
            SET state = 'queued', next_attempt_at = now() + ({delaySeconds} * interval '1 second'), updated_at = now()
            WHERE id = {jobId} AND state = 'running' AND attempts = {attempt}
            """, cancellationToken).ConfigureAwait(false);
        return requeued == 0 ? DeviceModelJobRetryOutcome.NotRunning : DeviceModelJobRetryOutcome.Requeued;
    }

    public async Task<int> DeleteExpiredAsync(TimeSpan retention, CancellationToken cancellationToken)
    {
        var jobs = await db.DeviceModelJobs
            .Where(job => db.DeviceModelJobs
                .Where(j => (j.State == DeviceModelJobStates.Done || j.State == DeviceModelJobStates.Applied
                        || j.State == DeviceModelJobStates.Unchanged || j.State == DeviceModelJobStates.Failed)
                    && j.UpdatedAtUtc < DateTimeOffset.UtcNow - retention)
                .OrderBy(j => j.UpdatedAtUtc).Take(ExpiredBatchSize).Select(j => j.Id).Contains(job.Id))
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        var events = await db.DeviceModelEvents
            .Where(ev => db.DeviceModelEvents
                .Where(e => e.CreatedAtUtc < DateTimeOffset.UtcNow - retention)
                .OrderBy(e => e.CreatedAtUtc).Take(ExpiredBatchSize).Select(e => e.Id).Contains(ev.Id))
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        return jobs + events;
    }

    public Task<DeviceModelJob?> ReadAsync(Guid jobId, CancellationToken cancellationToken)
        => db.DeviceModelJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken);

    private static bool IsUniqueViolation(DbUpdateException ex, string constraint)
        => ex.InnerException is PostgresException { SqlState: "23505" } pg && pg.ConstraintName == constraint;
}
