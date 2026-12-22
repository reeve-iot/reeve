using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authentication;

public sealed record UserGrants(IReadOnlyCollection<string> Roles, IReadOnlyCollection<string> Permissions)
{
    internal static UserGrants Of(IEnumerable<string> roles, IEnumerable<string> permissions) =>
        new(DistinctInOrder(roles), DistinctInOrder(permissions));

    private static string[] DistinctInOrder(IEnumerable<string> values) =>
        values.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
}

public interface IUserGrantSource
{
    Task<UserGrants?> ReadAsync(Guid userId, CancellationToken cancellationToken);
}

public sealed class SnapshotUserGrantSource(IConfigView<AccessState> access, ReeveDbContext dbContext) : IUserGrantSource
{
    public async Task<UserGrants?> ReadAsync(Guid userId, CancellationToken cancellationToken)
    {
        var state = access.Current;
        return state.Knows(userId) ? state.GrantsOf(userId) : await ReadFromDatabaseAsync(userId, cancellationToken);
    }

    private async Task<UserGrants?> ReadFromDatabaseAsync(Guid userId, CancellationToken cancellationToken)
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

        return UserGrants.Of(roles, permissions);
    }
}
