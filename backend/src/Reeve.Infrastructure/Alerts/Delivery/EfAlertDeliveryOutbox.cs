using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Alerts.Delivery;

public sealed class EfAlertDeliveryOutbox(ReeveDbContext db) : IAlertDeliveryOutbox
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    public async Task<IReadOnlyList<AlertDeliveryOutboxRow>> ClaimAsync(IReadOnlyCollection<Guid> runningSinks, IReadOnlyCollection<Guid> busySinks,
        int maxPerSink = 20, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runningSinks);
        ArgumentNullException.ThrowIfNull(busySinks);
        if (maxPerSink is < 1 or > 20)
            throw new ArgumentOutOfRangeException(nameof(maxPerSink), "A claim must contain between 1 and 20 rows of a sink.");
        var running = runningSinks.ToArray();
        var busy = busySinks.ToArray();
        return await db.AlertDeliveryOutbox.FromSql($"""
            WITH candidates AS (
                SELECT due.id FROM integration.plugin_instances AS sink
                CROSS JOIN LATERAL (
                    SELECT id FROM core.alert_delivery_outbox
                    WHERE sink_instance_id = sink."Id" AND state = 'Pending' AND next_attempt_at_utc <= now()
                      AND (claim_token IS NULL OR claimed_until_utc <= now())
                      AND (sink_instance_id = ANY({running}) OR NOT sink."IsEnabled" OR expires_at_utc <= now())
                    ORDER BY id
                    FOR UPDATE SKIP LOCKED LIMIT {maxPerSink}
                ) AS due
                WHERE sink."Id" <> ALL({busy})
            )
            UPDATE core.alert_delivery_outbox AS item
            SET claim_token = gen_random_uuid(), claimed_until_utc = now() + interval '2 minutes'
            FROM candidates WHERE item.id = candidates.id
            RETURNING item.*
            """).AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int?> BeginAttemptAsync(long id, Guid claimToken, CancellationToken cancellationToken = default)
    {
        var attempts = await db.Database.SqlQuery<int>($"""
            UPDATE core.alert_delivery_outbox
            SET attempts = attempts + 1, claimed_until_utc = now() + interval '2 minutes'
            WHERE id = {id} AND claim_token = {claimToken} AND state = 'Pending'
            RETURNING attempts AS "Value"
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return attempts.Count == 0 ? null : attempts[0];
    }

    public Task<bool> MarkSentAsync(long id, Guid claimToken, CancellationToken cancellationToken = default)
        => CompleteAsync(id, claimToken, "Sent", null, cancellationToken);

    public async Task<bool> RescheduleAsync(long id, Guid claimToken, TimeSpan delay, Exception reason, CancellationToken cancellationToken = default)
    {
        var error = AlertDeliveryRetryPolicy.FormatError(reason);
        var affected = await db.AlertDeliveryOutbox
            .Where(row => row.Id == id && row.ClaimToken == claimToken && row.State == "Pending")
            .ExecuteUpdateAsync(set => set
                .SetProperty(row => row.NextAttemptAtUtc, row => DateTimeOffset.UtcNow + delay)
                .SetProperty(row => row.ClaimToken, (Guid?)null)
                .SetProperty(row => row.ClaimedUntilUtc, (DateTimeOffset?)null)
                .SetProperty(row => row.LastError, error), cancellationToken).ConfigureAwait(false);
        return affected == 1;
    }

    public Task<bool> MarkFailedAsync(long id, Guid claimToken, string error, CancellationToken cancellationToken = default)
        => CompleteAsync(id, claimToken, "Failed", error, cancellationToken);

    public Task<bool> MarkSkippedAsync(long id, Guid claimToken, CancellationToken cancellationToken = default)
        => CompleteAsync(id, claimToken, "Skipped", null, cancellationToken);

    private async Task<bool> CompleteAsync(long id, Guid claimToken, string state, string? error, CancellationToken ct)
    {
        var affected = await db.AlertDeliveryOutbox
            .Where(row => row.Id == id && row.ClaimToken == claimToken && row.State == "Pending")
            .ExecuteUpdateAsync(set => set
                .SetProperty(row => row.State, state)
                .SetProperty(row => row.CompletedAtUtc, row => DateTimeOffset.UtcNow)
                .SetProperty(row => row.ClaimToken, (Guid?)null)
                .SetProperty(row => row.ClaimedUntilUtc, (DateTimeOffset?)null)
                .SetProperty(row => row.LastError, error), ct).ConfigureAwait(false);
        return affected == 1;
    }

    public Task<Guid> RecipientAsync(long userNotificationId, CancellationToken cancellationToken = default)
        => db.UserNotifications.Where(row => row.Id == userNotificationId).Select(row => row.UserId).SingleAsync(cancellationToken);

    public async Task<int> PurgeAsync(CancellationToken cancellationToken = default)
    {
        var rows = await db.AlertDeliveryOutbox
            .Where(row => row.State != "Pending" && row.CompletedAtUtc < DateTimeOffset.UtcNow - Retention)
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        return rows + await db.UserNotifications.Where(row => row.CreatedAtUtc < DateTimeOffset.UtcNow - Retention)
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }
}
