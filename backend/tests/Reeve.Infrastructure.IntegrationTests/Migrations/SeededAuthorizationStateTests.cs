using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class SeededAuthorizationStateTests
{
    [Fact]
    public async Task Fresh_database_carries_the_geofence_permission_pair()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(Fresh_database_carries_the_geofence_permission_pair));

        var codes = await db.Set<Permission>().Select(permission => permission.Code).ToListAsync();

        codes.Should().Contain(PermissionCodes.GeofencesManage,
            "GeofencesController is gated on a code of its own since the 2026-08-15 split");
        codes.Should().Contain(PermissionCodes.GeofencesView,
            "the map, the dashboard map widget and the geofence-trigger picker all read through this code");
    }

    [Fact]
    public async Task Roles_that_can_author_automations_can_also_read_and_manage_places()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(Roles_that_can_author_automations_can_also_read_and_manage_places));

        foreach (var roleId in new[] { SeedIds.AdministratorRoleId, SeedIds.PowerUserRoleId })
        {
            var codes = await GrantedCodesAsync(db, roleId);

            codes.Should().Contain(PermissionCodes.AutomationsManage);
            codes.Should().Contain(PermissionCodes.GeofencesManage,
                "a role that authors automations must keep the places those automations fire on");
            codes.Should().Contain(PermissionCodes.GeofencesView,
                "without the read half the geofence-trigger picker cannot list anything");
        }
    }

    [Fact]
    public async Task Household_member_cannot_install_blueprints()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(Household_member_cannot_install_blueprints));

        var codes = await GrantedCodesAsync(db, SeedIds.HouseholdMemberRoleId);

        codes.Should().NotContain(PermissionCodes.BlueprintsInstall,
            "installing a blueprint runs someone else's workflow definition; it was revoked from Household "
            + "Member on 2026-08-15 and must not come back through the seed");
        codes.Should().Contain(PermissionCodes.DevicesControl,
            "the revocation must not have taken the rest of the role with it");
    }

    private static async Task<List<string>> GrantedCodesAsync(Persistence.ReeveDbContext db, Guid roleId)
        => await db.Set<RolePermission>()
            .Where(grant => grant.RoleId == roleId)
            .Join(db.Set<Permission>(), grant => grant.PermissionId, permission => permission.Id,
                (_, permission) => permission.Code)
            .ToListAsync();
}
