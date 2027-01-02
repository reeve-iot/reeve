using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Alerts.Following;

internal static class AggregateAlert
{
    public static AlertFingerprint Fingerprint(string kind) =>
        AlertFingerprint.Create(AlertKindCatalog.All[kind], new Dictionary<string, string?>());

    public static async Task SettleAsync(ReeveDbContext db, EfAlertRegistry alerts, string kind, AlertRaiseRequest? wanted,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            await WriteAsync(alerts, kind, wanted, now, cancellationToken).ConfigureAwait(false);
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await WriteAsync(alerts, kind, wanted, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Task WriteAsync(EfAlertRegistry alerts, string kind, AlertRaiseRequest? wanted, DateTimeOffset now,
        CancellationToken cancellationToken) =>
        wanted is null
            ? alerts.SettleWithinAsync([], [Fingerprint(kind).Hash], now, cancellationToken)
            : alerts.SettleWithinAsync([wanted], [], now, cancellationToken);
}
