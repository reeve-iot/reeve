using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal static class RetiredAutoUpdateSubscriptions
{
    internal const string RepositoryRemovedReason = "repository_removed";

    internal static async Task AuditWithRemovalAsync(
        ReeveDbContext db, PluginRepository repository, Guid? actorUserId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var retired = await db.PluginAutoUpdateSubscriptions.AsNoTracking()
            .Where(s => s.RepositoryId == repository.Id && s.Mode != PluginAutoUpdateMode.None)
            .ToListAsync(cancellationToken);
        foreach (var sub in retired)
        {
            db.AuditEntries.Add(AuditWriter.Entity(
                new Reeve.Application.Auditing.AuditEntry(actorUserId, "plugin.autoupdate.unsubscribed", "PluginAutoUpdateSubscription", sub.Id, new
                {
                    sub.PluginTypeId,
                    previousMode = sub.Mode.ToString(),
                    parkedVersion = sub.PendingApprovalVersion,
                    repositoryId = repository.Id,
                    repository.Slug,
                    reason = RepositoryRemovedReason,
                }),
                now));
        }
    }
}
