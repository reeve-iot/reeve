using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Authentication;

internal static class OidcRoleSync
{
    internal static async Task<IReadOnlyList<Role>> ApplyAsync(
        ReeveDbContext dbContext,
        Guid userId,
        string providerName,
        string? rolesClaimName,
        IReadOnlyCollection<string> claimValues,
        DateTimeOffset nowUtc,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var normalizedClaimValues = claimValues.Select(value => value.ToUpperInvariant()).ToArray();
        var matchingRoles = await dbContext.Roles
            .WithPermissions()
            .Where(role => normalizedClaimValues.Contains(role.NormalizedName))
            .ToListAsync(cancellationToken);

        var rolesBefore = await dbContext.UserRoles
            .Where(userRole => userRole.UserId == userId)
            .Select(userRole => userRole.Role.Name)
            .ToListAsync(cancellationToken);

        var appliedRoles = matchingRoles.Count > 0
            ? matchingRoles
            : [await dbContext.Roles.WithPermissions().SingleAsync(role => role.Id == SeedIds.HouseholdMemberRoleId, cancellationToken)];

        var user = await dbContext.Users
            .Include(entity => entity.UserRoles)
            .SingleAsync(entity => entity.Id == userId, cancellationToken);
        var administratorKept = user.IsBuiltInAdministrator && appliedRoles.All(role => role.Id != Role.AdministratorId);
        if (administratorKept)
        {
            appliedRoles = [.. appliedRoles, await dbContext.Roles.WithPermissions().SingleAsync(role => role.Id == Role.AdministratorId, cancellationToken)];
        }

        user.ReplaceRoles(appliedRoles.Select(role => role.Id).ToArray(), nowUtc);

        var audit = OidcRoleSyncAudit.TryBuild(
            userId,
            providerName,
            rolesClaimName,
            claimValues,
            rolesBefore,
            appliedRoles.Select(role => role.Name).ToList(),
            matchingRoles.Count > 0,
            administratorKept,
            nowUtc);

        if (audit is not null)
        {
            dbContext.AuditEntries.Add(audit);

            if (matchingRoles.Count == 0)
            {
                logger?.LogWarning(
                    "OIDC role sync for user {UserId} on provider {Provider} fell back to Household Member. {Description}",
                    userId,
                    providerName,
                    audit.Description);
            }
        }

        if (administratorKept)
        {
            logger?.LogWarning(
                "OIDC role sync for user {UserId} on provider {Provider} kept Administrator on the built-in administrator, overriding the identity provider's claim.",
                userId,
                providerName);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return appliedRoles;
    }

    private static IQueryable<Role> WithPermissions(this DbSet<Role> roles)
    {
        return roles
            .Include(role => role.RolePermissions)
            .ThenInclude(mapping => mapping.Permission);
    }
}
