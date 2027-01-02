using Microsoft.EntityFrameworkCore;

namespace Reeve.Infrastructure.Persistence;

internal static class UserRows
{
    public static async Task<bool> LockForDeleteAsync(ReeveDbContext db, Guid userId, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<Guid>(
            $"SELECT \"Id\" AS \"Value\" FROM auth.users WHERE \"Id\" = {userId} FOR UPDATE")
            .ToListAsync(cancellationToken).ConfigureAwait(false)).Count > 0;

    public static async Task<bool> LockForReferenceAsync(ReeveDbContext db, Guid userId, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<Guid>(
            $"SELECT \"Id\" AS \"Value\" FROM auth.users WHERE \"Id\" = {userId} FOR KEY SHARE")
            .ToListAsync(cancellationToken).ConfigureAwait(false)).Count > 0;
}
