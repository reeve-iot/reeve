using Microsoft.EntityFrameworkCore;
using Reeve.Application.Alerts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Alerts;

public sealed class EfAlertSignInStateStore(ReeveDbContext db) : IAlertSignInStateStore
{
    public Task RecordSignInAsync(Guid userId, DateTimeOffset signedInAtUtc, CancellationToken cancellationToken = default) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.alert_user_state (user_id, last_sign_in_at_utc, previous_sign_in_at_utc)
            VALUES ({userId}, {signedInAtUtc}, NULL)
            ON CONFLICT (user_id) DO UPDATE SET
                previous_sign_in_at_utc = core.alert_user_state.last_sign_in_at_utc,
                last_sign_in_at_utc = EXCLUDED.last_sign_in_at_utc
            """, cancellationToken);
}
