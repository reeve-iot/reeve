using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class SceneControlGrant
{
    public static async Task GiveToHouseholdMembersAsync(ReeveDbContext dbContext)
    {
        if (!await dbContext.Permissions.AnyAsync(permission => permission.Code == PermissionCodes.ScenesControl))
        {
            dbContext.Permissions.Add(new Permission(
                SeedIds.PermissionScenesControlId, PermissionCodes.ScenesControl, "Use scenes", "Allows listing and activating scenes.", true));
        }

        dbContext.RolePermissions.Add(new RolePermission(SeedIds.HouseholdMemberRoleId, SeedIds.PermissionScenesControlId));
        await dbContext.SaveChangesAsync();
    }
}
