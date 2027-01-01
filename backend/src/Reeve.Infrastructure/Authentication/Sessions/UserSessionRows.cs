using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authentication.Sessions;

internal static class UserSessionRows
{
    public static Task<int> DeleteAsync(ReeveDbContext db, Guid userId, CancellationToken cancellationToken) =>
        db.UserSessions.Where(row => row.UserId == userId).ExecuteDeleteAsync(cancellationToken);

    public static Task<int> DeleteOfMembersAsync(ReeveDbContext db, Guid roleId, CancellationToken cancellationToken) =>
        db.UserSessions
            .Where(row => db.UserRoles.Any(member => member.RoleId == roleId && member.UserId == row.UserId))
            .ExecuteDeleteAsync(cancellationToken);
}
