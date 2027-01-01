using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Persistence;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins.Operations;

internal static class PluginOperationBooking
{
    public static async Task BookAsync(
        ReeveDbContext db, PluginOperation operation, ISystemClock clock, int maxAttempts, ILogger logger,
        CancellationToken cancellationToken)
    {
        var sub = await db.PluginAutoUpdateSubscriptions
            .SingleOrDefaultAsync(row => row.PluginTypeId == operation.PluginTypeId, cancellationToken)
            .ConfigureAwait(false);
        if (sub is null)
        {
            return;
        }

        var installed = (await db.FindInstallationAsync(sub.PluginTypeId, cancellationToken).ConfigureAwait(false))?.InstalledVersion;
        await new AutoUpdateRolloutLedger(new StagedAudit(db, clock), logger, clock, maxAttempts)
            .BookAsync(sub, operation, AutoUpdateMatcher.Higher(sub.BaselineVersion, installed), cancellationToken)
            .ConfigureAwait(false);
    }

    private sealed class StagedAudit(ReeveDbContext db, ISystemClock clock) : IAuditWriter
    {
        public Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            db.AuditEntries.Add(AuditWriter.Entity(entry, clock.UtcNow));
            return Task.CompletedTask;
        }
    }
}
