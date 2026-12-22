using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authentication;

public sealed record UserGrants(IReadOnlyCollection<string> Roles, IReadOnlyCollection<string> Permissions);

public interface IUserGrantSource
{
    Task<UserGrants?> ReadAsync(Guid userId, CancellationToken cancellationToken);
}

public sealed class DatabaseUserGrantSource(ReeveDbContext dbContext) : IUserGrantSource
{
    public async Task<UserGrants?> ReadAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!await dbContext.Users.AsNoTracking().AnyAsync(user => user.Id == userId && user.Status == UserStatus.Active, cancellationToken))
        {
            return null;
        }

        var roles = await dbContext.UserRoles.AsNoTracking()
            .Where(entity => entity.UserId == userId)
            .Select(entity => entity.Role.Name)
            .ToListAsync(cancellationToken);
        var permissions = await dbContext.UserRoles.AsNoTracking()
            .Where(entity => entity.UserId == userId)
            .SelectMany(entity => entity.Role.RolePermissions, (_, mapping) => mapping.Permission.Code)
            .ToListAsync(cancellationToken);

        return new UserGrants(
            roles.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            permissions.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }
}
