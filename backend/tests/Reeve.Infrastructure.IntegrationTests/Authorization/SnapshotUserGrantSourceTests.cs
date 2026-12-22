using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests.Authorization;

[Collection("InfrastructureIntegration")]
public sealed class SnapshotUserGrantSourceTests
{
    [Fact]
    public async Task ReadAsync_returns_the_roles_and_permissions_sign_in_resolves()
    {
        using var db = TestDbContextFactory.Create(nameof(ReadAsync_returns_the_roles_and_permissions_sign_in_resolves));
        var user = await AddUserAsync(db, UserStatus.Active, SeedIds.FamilyMemberRoleId, SeedIds.GuestRoleId);

        var grants = await new SnapshotUserGrantSource(AccessViews.Over(db), db).ReadAsync(user.Id, CancellationToken.None);

        var roles = await db.UserRoles.Where(entity => entity.UserId == user.Id)
            .Include(entity => entity.Role).ThenInclude(role => role.RolePermissions).ThenInclude(mapping => mapping.Permission)
            .Select(entity => entity.Role).ToListAsync();
        grants.Should().NotBeNull();
        grants!.Permissions.Should().NotBeEmpty().And.BeEquivalentTo(AuthorizationPolicyEvaluator.ResolvePermissions(roles));
        grants.Roles.Should().BeEquivalentTo(roles.Select(role => role.Name).Distinct());
    }

    [Fact]
    public async Task ReadAsync_no_longer_returns_a_grant_removed_from_the_role()
    {
        using var db = TestDbContextFactory.Create(nameof(ReadAsync_no_longer_returns_a_grant_removed_from_the_role));
        var user = await AddUserAsync(db, UserStatus.Active, SeedIds.FamilyMemberRoleId);
        var source = new SnapshotUserGrantSource(AccessViews.Over(db), db);
        var before = await source.ReadAsync(user.Id, CancellationToken.None);
        before!.Permissions.Should().Contain("devices.view");

        await db.RolePermissions
            .Where(entity => entity.RoleId == SeedIds.FamilyMemberRoleId && entity.Permission.Code == "devices.view")
            .ExecuteDeleteAsync();
        db.ChangeTracker.Clear();

        (await source.ReadAsync(user.Id, CancellationToken.None))!.Permissions.Should().NotContain("devices.view");
    }

    [Fact]
    public async Task ReadAsync_returns_nothing_for_an_unknown_user()
    {
        using var db = TestDbContextFactory.Create(nameof(ReadAsync_returns_nothing_for_an_unknown_user));

        (await new SnapshotUserGrantSource(AccessViews.Over(db), db).ReadAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(UserStatus.Disabled)]
    [InlineData(UserStatus.Pending)]
    public async Task ReadAsync_returns_nothing_for_a_user_who_cannot_sign_in(UserStatus status)
    {
        using var db = TestDbContextFactory.Create($"{nameof(ReadAsync_returns_nothing_for_a_user_who_cannot_sign_in)}_{status}");
        var user = await AddUserAsync(db, status, SeedIds.FamilyMemberRoleId);

        (await new SnapshotUserGrantSource(AccessViews.Over(db), db).ReadAsync(user.Id, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task ReadAsync_asks_the_database_for_a_user_created_after_the_snapshot()
    {
        using var db = TestDbContextFactory.Create(nameof(ReadAsync_asks_the_database_for_a_user_created_after_the_snapshot));
        var source = new SnapshotUserGrantSource(AccessViews.Of(AccessViews.Read(db)), db);
        var user = await AddUserAsync(db, UserStatus.Active, SeedIds.FamilyMemberRoleId);

        var grants = await source.ReadAsync(user.Id, CancellationToken.None);

        grants.Should().BeEquivalentTo(AccessViews.Read(db).GrantsOf(user.Id));
        grants!.Permissions.Should().Contain("devices.view");
    }

    private static async Task<User> AddUserAsync(Reeve.Infrastructure.Persistence.ReeveDbContext db, UserStatus status, params Guid[] roleIds)
    {
        var user = new User(Guid.NewGuid(), $"probe-{Guid.NewGuid():N}", "Probe", $"{Guid.NewGuid():N}@example.com", status, false);
        db.Users.Add(user);
        foreach (var roleId in roleIds)
        {
            db.UserRoles.Add(new UserRole(user.Id, roleId, DateTimeOffset.UtcNow));
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return user;
    }
}
