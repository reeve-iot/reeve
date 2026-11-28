using Microsoft.EntityFrameworkCore;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations;

internal static class AutomationFolderLock
{
    public static async Task<bool> TakeForDeleteAsync(ReeveDbContext db, Guid userId, Guid folderId, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<Guid>(
            $"SELECT \"Id\" AS \"Value\" FROM automation.automation_folders WHERE \"Id\" = {folderId} AND \"CreatedByUserId\" = {userId} FOR UPDATE")
            .ToListAsync(cancellationToken).ConfigureAwait(false)).Count > 0;

    public static async Task TakeForMoveInAsync(ReeveDbContext db, Guid userId, Guid folderId, CancellationToken cancellationToken)
    {
        var held = await db.Database.SqlQuery<Guid>(
            $"SELECT \"Id\" AS \"Value\" FROM automation.automation_folders WHERE \"Id\" = {folderId} AND \"CreatedByUserId\" = {userId} FOR KEY SHARE")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (held.Count == 0)
            throw new AutomationFolderNotFoundException(folderId);
    }

    public static async Task TakeForWorkflowWriteAsync(DbContext context, Guid folderId, CancellationToken cancellationToken)
    {
        if (Exempt.Value)
            return;

        var held = await context.Database.SqlQuery<Guid>(
            $"SELECT \"Id\" AS \"Value\" FROM automation.automation_folders WHERE \"Id\" = {folderId} FOR KEY SHARE")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (held.Count == 0)
            throw new AutomationFolderNotFoundException(folderId);
    }

    public static IDisposable ExemptWorkflowWrite()
    {
        var previous = Exempt.Value;
        Exempt.Value = true;
        return new Restore(previous);
    }

    private static readonly AsyncLocal<bool> Exempt = new();

    private sealed class Restore(bool previous) : IDisposable
    {
        public void Dispose() => Exempt.Value = previous;
    }
}
