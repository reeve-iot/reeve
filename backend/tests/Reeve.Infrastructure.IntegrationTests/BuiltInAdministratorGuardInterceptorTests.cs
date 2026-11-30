using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Administration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class BuiltInAdministratorGuardInterceptorTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

    private static ReeveDbContext CreateGuardedDb(string name) =>
        TestDbContextFactory.Create(name, interceptors: [new BuiltInAdministratorGuardInterceptor()]);

    private static async Task<User> SeedBuiltInAdministratorAsync(ReeveDbContext db, UserStatus status = UserStatus.Active)
    {
        var admin = new User(Guid.NewGuid(), "admin", "Admin", null, UserStatus.Active, true);
        admin.AssignRole(Role.AdministratorId, Now);
        db.Users.Add(admin);
        await db.SaveChangesAsync();
        if (status == UserStatus.Disabled)
        {
            await db.Users.Where(user => user.Id == admin.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(user => user.Status, status));
            db.Entry(admin).State = EntityState.Detached;
        }

        return admin;
    }

    private static async Task<User> SeedUserAsync(ReeveDbContext db, string name)
    {
        var user = new User(Guid.NewGuid(), name, name, null, UserStatus.Active, false);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private static async Task<User?> ReloadAsync(string dbName, Guid userId)
    {
        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        return await fresh.Users.AsNoTracking().Include(u => u.UserRoles).SingleOrDefaultAsync(u => u.Id == userId);
    }

    private static async Task AssertAdminStillActiveAndAdministratorAsync(string dbName, Guid adminId)
    {
        var user = await ReloadAsync(dbName, adminId);
        user!.Status.Should().Be(UserStatus.Active);
        user.UserRoles.Select(role => role.RoleId).Should().Contain(Role.AdministratorId);
    }

    private static async Task RefusedAsync(Func<Task> act, Guid userId)
    {
        (await act.Should().ThrowAsync<BuiltInAdministratorProtectedException>())
            .Which.UserId.Should().Be(userId);
    }

    [Fact]
    public async Task Removing_the_built_in_administrator_is_allowed()
    {
        var dbName = nameof(Removing_the_built_in_administrator_is_allowed);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);

        db.Users.Remove(admin);
        await db.SaveChangesAsync();

        (await ReloadAsync(dbName, admin.Id)).Should().BeNull();
    }

    [Fact]
    public async Task Removing_a_range_with_the_built_in_administrator_is_allowed()
    {
        var dbName = nameof(Removing_a_range_with_the_built_in_administrator_is_allowed);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);

        db.Users.RemoveRange(admin);
        await db.SaveChangesAsync();

        (await ReloadAsync(dbName, admin.Id)).Should().BeNull();
    }

    [Fact]
    public async Task Marking_the_built_in_administrator_deleted_is_allowed()
    {
        var dbName = nameof(Marking_the_built_in_administrator_deleted_is_allowed);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);

        db.Entry(admin).State = EntityState.Deleted;
        await db.SaveChangesAsync();

        (await ReloadAsync(dbName, admin.Id)).Should().BeNull();
    }

    [Fact]
    public async Task Setting_the_built_in_administrators_status_via_entry_is_refused_and_not_persisted()
    {
        var dbName = nameof(Setting_the_built_in_administrators_status_via_entry_is_refused_and_not_persisted);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);

        db.Entry(admin).Property(user => user.Status).CurrentValue = UserStatus.Disabled;

        await RefusedAsync(() => db.SaveChangesAsync(), admin.Id);
        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task Setting_the_built_in_administrators_status_by_reflection_is_refused_and_not_persisted()
    {
        var dbName = nameof(Setting_the_built_in_administrators_status_by_reflection_is_refused_and_not_persisted);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);

        typeof(User).GetProperty(nameof(User.Status))!.SetValue(admin, UserStatus.Disabled);

        await RefusedAsync(() => db.SaveChangesAsync(), admin.Id);
        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task Clearing_the_built_in_administrators_flag_is_refused_and_not_persisted()
    {
        var dbName = nameof(Clearing_the_built_in_administrators_flag_is_refused_and_not_persisted);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);

        db.Entry(admin).Property(user => user.IsBuiltInAdministrator).CurrentValue = false;
        db.Entry(admin).Property(user => user.Status).CurrentValue = UserStatus.Disabled;

        await RefusedAsync(() => db.SaveChangesAsync(), admin.Id);
        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task Setting_the_flag_on_an_ordinary_user_is_refused_and_not_persisted()
    {
        var dbName = nameof(Setting_the_flag_on_an_ordinary_user_is_refused_and_not_persisted);
        using var db = CreateGuardedDb(dbName);
        var user = await SeedUserAsync(db, "member");

        db.Entry(user).Property(entity => entity.IsBuiltInAdministrator).CurrentValue = true;

        await RefusedAsync(() => db.SaveChangesAsync(), user.Id);
        (await ReloadAsync(dbName, user.Id))!.IsBuiltInAdministrator.Should().BeFalse();
    }

    [Fact]
    public async Task Removing_the_built_in_administrators_administrator_role_link_is_refused_and_not_persisted()
    {
        var dbName = nameof(Removing_the_built_in_administrators_administrator_role_link_is_refused_and_not_persisted);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);

        db.UserRoles.Remove(admin.UserRoles.Single(role => role.RoleId == Role.AdministratorId));

        await RefusedAsync(() => db.SaveChangesAsync(), admin.Id);
        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task Removing_administrator_role_rows_loaded_without_their_user_is_refused_and_not_persisted()
    {
        var dbName = nameof(Removing_administrator_role_rows_loaded_without_their_user_is_refused_and_not_persisted);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);

        db.UserRoles.RemoveRange(await db.UserRoles.Where(role => role.RoleId == Role.AdministratorId).ToListAsync());

        await RefusedAsync(() => db.SaveChangesAsync(), admin.Id);
        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task Removing_an_attached_administrator_role_row_is_refused_and_not_persisted()
    {
        var dbName = nameof(Removing_an_attached_administrator_role_row_is_refused_and_not_persisted);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);

        db.ChangeTracker.Clear();
        db.UserRoles.Remove(new UserRole(admin.Id, Role.AdministratorId, Now));

        await RefusedAsync(() => db.SaveChangesAsync(), admin.Id);
        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task Attaching_a_stub_of_the_built_in_administrator_and_disabling_it_is_refused_and_not_persisted()
    {
        var dbName = nameof(Attaching_a_stub_of_the_built_in_administrator_and_disabling_it_is_refused_and_not_persisted);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);

        db.ChangeTracker.Clear();
        var stub = new User(admin.Id, "admin", "Admin", null, UserStatus.Active, false);
        db.Users.Attach(stub);
        db.Entry(stub).Property(user => user.Status).CurrentValue = UserStatus.Disabled;

        await RefusedAsync(() => db.SaveChangesAsync(), admin.Id);
        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task Deleting_the_administrator_role_is_refused_and_not_persisted()
    {
        var dbName = nameof(Deleting_the_administrator_role_is_refused_and_not_persisted);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);
        var role = await db.Roles.SingleAsync(entity => entity.Id == Role.AdministratorId);

        db.Roles.Remove(role);

        var act = () => db.SaveChangesAsync();
        await act.Should().ThrowAsync<DeleteRoleNotAllowedException>();
        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task Deleting_the_administrator_role_alone_is_refused()
    {
        var dbName = nameof(Deleting_the_administrator_role_alone_is_refused);
        using (var seed = CreateGuardedDb(dbName))
            await SeedBuiltInAdministratorAsync(seed);

        using var db = CreateGuardedDb(dbName);
        var role = await db.Roles.SingleAsync(entity => entity.Id == Role.AdministratorId);
        db.Roles.Remove(role);

        var act = () => db.SaveChangesAsync();
        await act.Should().ThrowAsync<DeleteRoleNotAllowedException>();
    }

    [Fact]
    public async Task Re_enabling_a_disabled_built_in_administrator_is_allowed()
    {
        var dbName = nameof(Re_enabling_a_disabled_built_in_administrator_is_allowed);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db, UserStatus.Disabled);

        (await db.Users.SingleAsync(entity => entity.Id == admin.Id)).SetStatus(UserStatus.Active);
        await db.SaveChangesAsync();

        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task Updating_an_unchanged_disabled_built_in_administrator_is_allowed()
    {
        var dbName = nameof(Updating_an_unchanged_disabled_built_in_administrator_is_allowed);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db, UserStatus.Disabled);

        db.Users.Update(await db.Users.SingleAsync(entity => entity.Id == admin.Id));
        await db.SaveChangesAsync();

        (await ReloadAsync(dbName, admin.Id))!.Status.Should().Be(UserStatus.Disabled);
    }

    [Fact]
    public async Task Updating_an_unchanged_active_built_in_administrator_is_allowed()
    {
        var dbName = nameof(Updating_an_unchanged_active_built_in_administrator_is_allowed);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);

        db.Users.Update(await db.Users.SingleAsync(entity => entity.Id == admin.Id));
        await db.SaveChangesAsync();

        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task Updating_a_stub_with_the_built_in_administrators_values_is_allowed()
    {
        var dbName = nameof(Updating_a_stub_with_the_built_in_administrators_values_is_allowed);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);
        db.ChangeTracker.Clear();

        db.Users.Update(new User(admin.Id, "admin", "Admin", null, UserStatus.Active, true));
        await db.SaveChangesAsync();

        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task Updating_a_disabled_stub_of_the_built_in_administrator_is_refused()
    {
        var dbName = nameof(Updating_a_disabled_stub_of_the_built_in_administrator_is_refused);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);
        db.ChangeTracker.Clear();

        db.Users.Update(new User(admin.Id, "admin", "Admin", null, UserStatus.Disabled, true));

        await RefusedAsync(() => db.SaveChangesAsync(), admin.Id);
        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task Updating_an_unflagged_stub_of_the_built_in_administrator_is_refused()
    {
        var dbName = nameof(Updating_an_unflagged_stub_of_the_built_in_administrator_is_refused);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);
        db.ChangeTracker.Clear();

        db.Users.Update(new User(admin.Id, "admin", "Admin", null, UserStatus.Active, false));

        await RefusedAsync(() => db.SaveChangesAsync(), admin.Id);
        (await ReloadAsync(dbName, admin.Id))!.IsBuiltInAdministrator.Should().BeTrue();
    }

    [Fact]
    public async Task Marking_status_modified_on_a_disabled_stub_is_refused()
    {
        var dbName = nameof(Marking_status_modified_on_a_disabled_stub_is_refused);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);
        db.ChangeTracker.Clear();
        var stub = new User(admin.Id, "admin", "Admin", null, UserStatus.Disabled, true);
        db.Users.Attach(stub);
        db.Entry(stub).Property(user => user.Status).IsModified = true;

        await RefusedAsync(() => db.SaveChangesAsync(), admin.Id);
        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task Replacing_the_built_in_administrator_with_a_disabled_instance_is_refused()
    {
        var dbName = nameof(Replacing_the_built_in_administrator_with_a_disabled_instance_is_refused);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);
        db.ChangeTracker.Clear();
        db.Users.Remove(await db.Users.SingleAsync(user => user.Id == admin.Id));
        db.Users.Add(new User(admin.Id, "admin", "Admin", null, UserStatus.Disabled, true));

        await RefusedAsync(() => db.SaveChangesAsync(), admin.Id);
        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task Replacing_the_built_in_administrator_cannot_drop_its_administrator_link()
    {
        var dbName = nameof(Replacing_the_built_in_administrator_cannot_drop_its_administrator_link);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);
        db.ChangeTracker.Clear();
        var loaded = await db.Users.Include(user => user.UserRoles).SingleAsync(user => user.Id == admin.Id);
        db.Users.Remove(loaded);
        db.Users.Add(new User(admin.Id, "admin", "Admin", null, UserStatus.Active, true));

        var refused = false;
        try
        {
            await db.SaveChangesAsync();
        }
        catch (BuiltInAdministratorProtectedException)
        {
            refused = true;
        }

        var reloaded = await ReloadAsync(dbName, admin.Id);
        (refused || reloaded is null || reloaded.UserRoles.Any(role => role.RoleId == Role.AdministratorId))
            .Should().BeTrue("a surviving flagged account must keep Administrator");
    }

    [Fact]
    public async Task Adding_a_disabled_flagged_account_is_refused()
    {
        var dbName = nameof(Adding_a_disabled_flagged_account_is_refused);
        using var db = CreateGuardedDb(dbName);
        var id = Guid.NewGuid();
        db.Users.Add(new User(id, "admin2", "Admin 2", null, UserStatus.Disabled, true));

        await RefusedAsync(() => db.SaveChangesAsync(), id);
    }

    [Fact]
    public async Task Replacing_the_built_in_administrator_with_an_active_administrator_is_allowed()
    {
        var dbName = nameof(Replacing_the_built_in_administrator_with_an_active_administrator_is_allowed);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);
        db.ChangeTracker.Clear();
        var loaded = await db.Users.SingleAsync(user => user.Id == admin.Id);
        db.Users.Remove(loaded);
        db.Users.Add(new User(admin.Id, "admin", "Admin", null, UserStatus.Active, true));

        await db.SaveChangesAsync();

        await AssertAdminStillActiveAndAdministratorAsync(dbName, admin.Id);
    }

    [Fact]
    public async Task An_ordinary_user_can_be_disabled_and_deleted()
    {
        var dbName = nameof(An_ordinary_user_can_be_disabled_and_deleted);
        using var db = CreateGuardedDb(dbName);
        var user = await SeedUserAsync(db, "member");

        db.Entry(user).Property(entity => entity.Status).CurrentValue = UserStatus.Disabled;
        await db.SaveChangesAsync();

        db.Users.Remove(user);
        await db.SaveChangesAsync();

        (await ReloadAsync(dbName, user.Id)).Should().BeNull();
    }

    [Fact]
    public async Task An_ordinary_user_can_lose_the_administrator_role()
    {
        var dbName = nameof(An_ordinary_user_can_lose_the_administrator_role);
        using var db = CreateGuardedDb(dbName);
        var user = await SeedUserAsync(db, "second-admin");
        user.AssignRole(Role.AdministratorId, Now);
        await db.SaveChangesAsync();

        db.UserRoles.Remove(user.UserRoles.Single(role => role.RoleId == Role.AdministratorId));
        await db.SaveChangesAsync();

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await fresh.UserRoles.AnyAsync(role => role.UserId == user.Id && role.RoleId == Role.AdministratorId))
            .Should().BeFalse();
    }

    [Fact]
    public async Task The_built_in_administrator_can_be_updated_in_allowed_ways()
    {
        var dbName = nameof(The_built_in_administrator_can_be_updated_in_allowed_ways);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);

        admin.UpdateProfile("Renamed Admin", "renamed@example.com");
        await db.SaveChangesAsync();

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        var reloaded = await fresh.Users.AsNoTracking().SingleAsync(entity => entity.Id == admin.Id);
        reloaded.DisplayName.Should().Be("Renamed Admin");
        reloaded.Status.Should().Be(UserStatus.Active);
    }

    [Fact]
    public async Task Moving_a_disabled_built_in_administrator_to_another_invalid_status_is_refused()
    {
        var dbName = nameof(Moving_a_disabled_built_in_administrator_to_another_invalid_status_is_refused);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db, UserStatus.Disabled);
        db.Users.Update(new User(admin.Id, "admin", "Admin", null, UserStatus.Pending, true));

        await RefusedAsync(() => db.SaveChangesAsync(), admin.Id);
        (await ReloadAsync(dbName, admin.Id))!.Status.Should().Be(UserStatus.Disabled);
    }

    [Fact]
    public async Task A_disabled_built_in_administrator_cannot_lose_its_administrator_link()
    {
        var dbName = nameof(A_disabled_built_in_administrator_cannot_lose_its_administrator_link);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db, UserStatus.Disabled);
        db.ChangeTracker.Clear();
        var link = await db.UserRoles.SingleAsync(row => row.UserId == admin.Id && row.RoleId == Role.AdministratorId);
        db.UserRoles.Remove(link);

        await RefusedAsync(() => db.SaveChangesAsync(), admin.Id);
        (await ReloadAsync(dbName, admin.Id))!.UserRoles.Should().Contain(row => row.RoleId == Role.AdministratorId);
    }

    [Fact]
    public async Task A_built_in_administrator_without_its_link_cannot_be_disabled()
    {
        var dbName = nameof(A_built_in_administrator_without_its_link_cannot_be_disabled);
        using var db = CreateGuardedDb(dbName);
        var admin = await SeedBuiltInAdministratorAsync(db);
        await db.UserRoles.Where(row => row.UserId == admin.Id).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
        db.Users.Update(new User(admin.Id, "admin", "Admin", null, UserStatus.Disabled, true));

        await RefusedAsync(() => db.SaveChangesAsync(), admin.Id);
        (await ReloadAsync(dbName, admin.Id))!.Status.Should().Be(UserStatus.Active);
    }

    [Fact]
    public async Task Flagging_an_existing_active_administrator_is_allowed()
    {
        var dbName = nameof(Flagging_an_existing_active_administrator_is_allowed);
        using var db = CreateGuardedDb(dbName);
        var user = new User(Guid.NewGuid(), "peer", "Peer", null, UserStatus.Active, false);
        user.AssignRole(Role.AdministratorId, Now);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        db.Users.Update(new User(user.Id, "peer", "Peer", null, UserStatus.Active, true));

        await db.SaveChangesAsync();

        (await ReloadAsync(dbName, user.Id))!.IsBuiltInAdministrator.Should().BeTrue();
    }

}
