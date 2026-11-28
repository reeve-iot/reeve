using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Alerts.Delivery;

public sealed class EfAlertDeliveryOutbox(ReeveDbContext db) : IAlertDeliveryOutbox
{
    public async Task<IReadOnlyList<AlertDeliveryOutboxRow>> ClaimAsync(int max = 20, CancellationToken cancellationToken = default)
    {
        if (max is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(max), "A claim must contain between 1 and 20 rows.");
        var claimed = await db.AlertDeliveryOutbox.FromSql($"""
            WITH candidates AS (
                SELECT id FROM core.alert_delivery_outbox
                WHERE state = 'Pending' AND next_attempt_at_utc <= now()
                  AND (claim_token IS NULL OR claimed_until_utc <= now())
                ORDER BY id
                FOR UPDATE SKIP LOCKED LIMIT {max}
            )
            UPDATE core.alert_delivery_outbox AS item
            SET claim_token = gen_random_uuid(), claimed_until_utc = now() + interval '2 minutes'
            FROM candidates WHERE item.id = candidates.id
            RETURNING item.*
            """).AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return claimed;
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

    public async Task<bool> RescheduleAsync(long id, Guid claimToken, int attempts, CancellationToken cancellationToken = default)
    {
        if (AlertDeliveryRetryPolicy.ShouldFail(attempts)) throw new ArgumentOutOfRangeException(nameof(attempts), "The final failed attempt must be marked Failed.");
        var delay = AlertDeliveryRetryPolicy.BackoffForAttempt(attempts);
        var affected = await db.AlertDeliveryOutbox
            .Where(row => row.Id == id && row.ClaimToken == claimToken && row.State == "Pending")
            .ExecuteUpdateAsync(set => set
                .SetProperty(row => row.NextAttemptAtUtc, row => DateTimeOffset.UtcNow + delay)
                .SetProperty(row => row.ClaimToken, (Guid?)null)
                .SetProperty(row => row.ClaimedUntilUtc, (DateTimeOffset?)null), cancellationToken).ConfigureAwait(false);
        return affected == 1;
    }

    public Task<bool> MarkFailedAsync(long id, Guid claimToken, Exception exception, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return CompleteAsync(id, claimToken, "Failed", AlertDeliveryRetryPolicy.FormatError(exception), cancellationToken);
    }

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

    public Task<int> PurgeCompletedAsync(CancellationToken cancellationToken = default)
        => db.AlertDeliveryOutbox
            .Where(row => row.State != "Pending" && row.CompletedAtUtc < DateTimeOffset.UtcNow - TimeSpan.FromDays(7))
            .ExecuteDeleteAsync(cancellationToken);
}
