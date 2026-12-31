using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Widgets;

internal static class WidgetRepositoryRemoval
{
    public static async Task<IDbContextTransaction?> BeginAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.Database.IsNpgsql() ? await db.Database.BeginTransactionAsync(cancellationToken) : null;

    public static async Task<ILookup<Guid, string>> LockAndReadInstalledAsync(
        ReeveDbContext db, IReadOnlyCollection<Guid> repositoryIds, CancellationToken cancellationToken)
    {
        var ids = repositoryIds.ToArray();
        if (db.Database.IsNpgsql())
        {
            await db.Database.SqlQuery<Guid>(
                    $"SELECT \"Id\" AS \"Value\" FROM widgets.widget_repositories WHERE \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE")
                .ToListAsync(cancellationToken);
        }

        var installed = await db.WidgetInstallations
            .AsNoTracking()
            .Where(i => ids.Contains(i.RepositoryId))
            .Select(i => new { i.RepositoryId, i.WidgetId })
            .ToListAsync(cancellationToken);
        return installed.ToLookup(i => i.RepositoryId, i => i.WidgetId);
    }
}
