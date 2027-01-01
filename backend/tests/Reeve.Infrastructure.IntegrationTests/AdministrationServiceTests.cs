using Reeve.Application.Generations;
using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Reeve.Application.Administration;
using Reeve.Application.Authentication;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Scenes;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Administration;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using NSubstitute;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class AdministrationServiceTests
{
    private static AdministrationService CreateService(ReeveDbContext dbContext, IAuthorizationService? authService = null, ISessionStore? sessionStore = null, IHubCredentialRevocationNotifier? revocations = null)
    {
        if (authService is null)
        {
            authService = Substitute.For<IAuthorizationService>();
            authService.GetGrantablePermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns((IReadOnlySet<string>?)null);
        }
        sessionStore ??= Substitute.For<ISessionStore>();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var settingsStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Integrations.IntegrationSettingsStore>.Instance);
        return new AdministrationService(dbContext, dbContext.WorkflowStore(), WorkflowContextForTests.TransactionFor(dbContext), new Pbkdf2PasswordHasher(), new PasswordPolicyValidator(), authService, sessionStore, revocations ?? Substitute.For<IHubCredentialRevocationNotifier>(), clock, new Reeve.Tests.Shared.OidcConfigFromStore(settingsStore), new SignInMethodReader(dbContext, new Reeve.Tests.Shared.OidcConfigFromStore(settingsStore)), HomeConfigs.Over(dbContext), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
            new Reeve.Infrastructure.Locations.UserPresenceDeviceRemoval(dbContext, Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
                Substitute.For<Reeve.Application.Devices.ILogicalDeviceRealtimeNotifier>(),
                NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
                Substitute.For<Reeve.Application.Devices.IDeviceViewerSnapshotProvider>()), SignInAudits.Recorded);
    }

    private static async Task<User> CreateUserAsync(ReeveDbContext dbContext, string userName, Guid roleId, DateTimeOffset now)
    {
        var user = new User(Guid.NewGuid(), userName, userName, $"{userName}@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, roleId, now));
        await dbContext.SaveChangesAsync();
        return user;
    }

    private static async Task<User> CreateBuiltInAdministratorAsync(ReeveDbContext dbContext, DateTimeOffset now)
    {
        var user = new User(Guid.NewGuid(), "admin", "Admin", "admin@example.com", UserStatus.Active, true);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.AdministratorRoleId, now));
        await dbContext.SaveChangesAsync();
        return user;
    }

    [Fact]
    public async Task GetUsersAsync_returns_empty_when_no_users_exist()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetUsersAsync_returns_empty_when_no_users_exist));
        var service = CreateService(dbContext);

        var result = await service.GetUsersAsync(Guid.NewGuid());

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetUsersAsync_returns_users_with_roles()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetUsersAsync_returns_users_with_roles));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var service = CreateService(dbContext);

        var result = await service.GetUsersAsync(admin.Id);

        result.Should().ContainSingle(u => u.UserName == "admin");
        result.Single(u => u.UserName == "admin").RoleIds.Should().NotBeEmpty();
    }

    [Fact]
    public async Task GetUsersAsync_returns_multiple_users_ordered_by_display_name()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetUsersAsync_returns_multiple_users_ordered_by_display_name));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var zebra = new User(Guid.NewGuid(), "zebra", "Zebra User", "zebra@example.com", UserStatus.Active, false);
        var alpha = new User(Guid.NewGuid(), "alpha", "Alpha User", "alpha@example.com", UserStatus.Active, false);
        dbContext.Users.AddRange(zebra, alpha);
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext);

        var result = await service.GetUsersAsync(Guid.NewGuid());

        result.Select(u => u.DisplayName).Should().ContainInOrder("Alpha User", "Zebra User");
    }

    [Fact]
    public async Task CreateUserAsync_creates_user_with_hashed_password()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateUserAsync_creates_user_with_hashed_password));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var service = CreateService(dbContext);

        var response = await service.CreateUserAsync(admin.Id, new CreateAdminUserRequest("newuser", "New User", "new@example.com", "Active", "SecurePass123!", null));

        response.UserName.Should().Be("newuser");
        response.HasLocalCredential.Should().BeTrue();
    }

    [Fact]
    public async Task CreateUserAsync_creates_audit_entry()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateUserAsync_creates_audit_entry));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var service = CreateService(dbContext);

        await service.CreateUserAsync(admin.Id, new CreateAdminUserRequest("newuser2", "New User 2", "new2@example.com", "Active", "SecurePass123!", null));

        dbContext.AuditEntries.Should().Contain(e => e.EventType == "admin.users.created");
    }

    [Fact]
    public async Task CreateUserAsync_throws_when_username_already_taken()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateUserAsync_throws_when_username_already_taken));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var service = CreateService(dbContext);
        await service.CreateUserAsync(admin.Id, new CreateAdminUserRequest("duplicate", "Dup User", "dup@example.com", "Active", "SecurePass123!", null));

        var action = () => service.CreateUserAsync(admin.Id, new CreateAdminUserRequest("duplicate", "Dup User 2", "dup2@example.com", "Active", "SecurePass123!", null));

        await action.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task UpdateUserAsync_updates_display_name_and_email()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserAsync_updates_display_name_and_email));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var service = CreateService(dbContext);

        var response = await service.UpdateUserAsync(admin.Id, admin.Id, new UpdateAdminUserRequest("Updated Name", "updated@example.com", "Active", null));

        response.DisplayName.Should().Be("Updated Name");
        response.Email.Should().Be("updated@example.com");
    }

    [Fact]
    public async Task UpdateUserAsync_creates_audit_entry()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserAsync_creates_audit_entry));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var service = CreateService(dbContext);

        await service.UpdateUserAsync(admin.Id, admin.Id, new UpdateAdminUserRequest("Updated Name", "updated@example.com", "Active", null));

        dbContext.AuditEntries.Should().Contain(e => e.EventType == "admin.users.updated");
    }

    [Fact]
    public async Task UpdateUserAsync_publishes_user_hint_after_disabling_commit()
    {
        var commits = new CommitTrackingInterceptor();
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserAsync_publishes_user_hint_after_disabling_commit), interceptors: [commits]);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        commits.Reset();
        var sessionStore = Substitute.For<ISessionStore>();
        sessionStore.AnnounceUserSessionsEndedAsync(member.Id).Returns(_ =>
        {
            commits.CommittedTransactions.Should().BeGreaterThan(0);
            dbContext.Users.Single(x => x.Id == member.Id).Status.Should().Be(UserStatus.Disabled);
            return Task.CompletedTask;
        });
        var service = CreateService(dbContext, sessionStore: sessionStore);

        await service.UpdateUserAsync(admin.Id, member.Id, new UpdateAdminUserRequest("member", null, "Disabled", null));

        await sessionStore.Received(1).AnnounceUserSessionsEndedAsync(member.Id);
    }

    [Fact]
    public async Task UpdateUserAsync_does_not_publish_when_the_status_commit_fails()
    {
        var failure = new FailNextSaveInterceptor();
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserAsync_does_not_publish_when_the_status_commit_fails), interceptors: [failure]);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var sessionStore = Substitute.For<ISessionStore>();
        var service = CreateService(dbContext, sessionStore: sessionStore);
        failure.FailNext = true;

        var action = () => service.UpdateUserAsync(admin.Id, member.Id, new UpdateAdminUserRequest("member", null, "Disabled", null));
        await action.Should().ThrowAsync<InvalidOperationException>();

        await sessionStore.DidNotReceive().AnnounceUserSessionsEndedAsync(Arg.Any<Guid>());
    }

    [Theory]
    [InlineData("Disabled")]
    [InlineData("Pending")]
    public async Task UpdateUserAsync_refuses_to_take_the_built_in_administrator_out_of_Active_even_with_another_admin(string status)
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserAsync_refuses_to_take_the_built_in_administrator_out_of_Active_even_with_another_admin) + status);
        var now = DateTimeOffset.UtcNow;
        var builtIn = await CreateBuiltInAdministratorAsync(dbContext, now);
        await CreateUserAsync(dbContext, "second-admin", SeedIds.AdministratorRoleId, now);
        var sessionStore = Substitute.For<ISessionStore>();
        var service = CreateService(dbContext, sessionStore: sessionStore);

        var action = () => service.UpdateUserAsync(builtIn.Id, builtIn.Id, new UpdateAdminUserRequest("Admin", "admin@example.com", status, null));

        await action.Should().ThrowAsync<BuiltInAdministratorProtectedException>();
        (await dbContext.Users.AsNoTracking().SingleAsync(entity => entity.Id == builtIn.Id)).Status.Should().Be(UserStatus.Active);
        await sessionStore.DidNotReceive().AnnounceUserSessionsEndedAsync(builtIn.Id);
    }

    [Fact]
    public async Task A_sole_built_in_administrator_is_refused_as_the_built_in_administrator_not_as_the_last_one()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_sole_built_in_administrator_is_refused_as_the_built_in_administrator_not_as_the_last_one));
        var builtIn = await CreateBuiltInAdministratorAsync(dbContext, DateTimeOffset.UtcNow);
        var service = CreateService(dbContext);

        var disable = () => service.UpdateUserAsync(builtIn.Id, builtIn.Id, new UpdateAdminUserRequest("Admin", "admin@example.com", "Disabled", null));
        var demote = () => service.UpdateUserRolesAsync(builtIn.Id, builtIn.Id, new UpdateUserRolesRequest([SeedIds.HouseholdMemberRoleId]));

        await disable.Should().ThrowAsync<BuiltInAdministratorProtectedException>();
        await demote.Should().ThrowAsync<BuiltInAdministratorProtectedException>();
    }

    [Fact]
    public async Task UpdateUserAsync_still_disables_an_administrator_who_is_not_the_built_in_one()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserAsync_still_disables_an_administrator_who_is_not_the_built_in_one));
        var now = DateTimeOffset.UtcNow;
        var builtIn = await CreateBuiltInAdministratorAsync(dbContext, now);
        var second = await CreateUserAsync(dbContext, "second-admin", SeedIds.AdministratorRoleId, now);
        var service = CreateService(dbContext);

        var response = await service.UpdateUserAsync(builtIn.Id, second.Id, new UpdateAdminUserRequest("Second", "second@example.com", "Disabled", null));

        response.Status.Should().Be("Disabled");
    }

    [Fact]
    public async Task UpdateUserRolesAsync_refuses_to_take_the_Administrator_role_from_the_built_in_administrator()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserRolesAsync_refuses_to_take_the_Administrator_role_from_the_built_in_administrator));
        var now = DateTimeOffset.UtcNow;
        var builtIn = await CreateBuiltInAdministratorAsync(dbContext, now);
        await CreateUserAsync(dbContext, "second-admin", SeedIds.AdministratorRoleId, now);
        var service = CreateService(dbContext);

        var action = () => service.UpdateUserRolesAsync(builtIn.Id, builtIn.Id, new UpdateUserRolesRequest([SeedIds.HouseholdMemberRoleId]));

        await action.Should().ThrowAsync<BuiltInAdministratorProtectedException>();
        (await dbContext.UserRoles.AsNoTracking().AnyAsync(entity => entity.UserId == builtIn.Id && entity.RoleId == SeedIds.AdministratorRoleId))
            .Should().BeTrue();
    }

    [Fact]
    public async Task UpdateUserRolesAsync_lets_the_built_in_administrator_add_a_role_beside_Administrator()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserRolesAsync_lets_the_built_in_administrator_add_a_role_beside_Administrator));
        var now = DateTimeOffset.UtcNow;
        var builtIn = await CreateBuiltInAdministratorAsync(dbContext, now);
        var service = CreateService(dbContext);

        var response = await service.UpdateUserRolesAsync(builtIn.Id, builtIn.Id, new UpdateUserRolesRequest([SeedIds.AdministratorRoleId, SeedIds.HouseholdMemberRoleId]));

        response.RoleIds.Should().Contain([SeedIds.AdministratorRoleId, SeedIds.HouseholdMemberRoleId]);
    }

    [Fact]
    public async Task UpdateUserAsync_throws_when_user_not_found()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserAsync_throws_when_user_not_found));
        var service = CreateService(dbContext);
        var nonExistentId = Guid.NewGuid();

        var action = () => service.UpdateUserAsync(Guid.NewGuid(), nonExistentId, new UpdateAdminUserRequest("Name", "email@example.com", "Active", null));

        await action.Should().ThrowAsync<UserNotFoundException>();
    }

    [Fact]
    public async Task DeleteUserAsync_deletes_a_regular_user()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DeleteUserAsync_deletes_a_regular_user));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var service = CreateService(dbContext);

        await service.DeleteUserAsync(admin.Id, member.Id);

        dbContext.Users.Should().NotContain(u => u.Id == member.Id);
        dbContext.AuditEntries.Should().Contain(e => e.EventType == "admin.users.deleted");
    }

    [Fact]
    public async Task DeleteUserAsync_removes_the_geofences_the_user_created_and_their_direction_latches()
    {
        var changes = Substitute.For<IChangeChannel>();
        using var dbContext = WatchedDbContext.Create(nameof(DeleteUserAsync_removes_the_geofences_the_user_created_and_their_direction_latches), changes);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var other = await CreateUserAsync(dbContext, "other", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var school = new Geofence(Guid.NewGuid(), "School", 52.0, 21.0, 100, member.Id);
        var office = new Geofence(Guid.NewGuid(), "Office", 52.1, 21.1, 100, other.Id);
        dbContext.Geofences.AddRange(school, office);
        dbContext.UserGeofenceSignals.AddRange(
            new UserGeofenceSignal(other.Id, school.Id, true, clock.UtcNow),
            new UserGeofenceSignal(member.Id, office.Id, true, clock.UtcNow),
            new UserGeofenceSignal(other.Id, office.Id, true, clock.UtcNow));
        await dbContext.SaveChangesAsync();
        dbContext.ChangeTracker.Clear();
        var service = CreateService(dbContext);
        changes.ClearReceivedCalls();

        await service.DeleteUserAsync(admin.Id, member.Id);

        await changes.Received(1).PublishAsync(Arg.Is<ChangeSet>(set => set.Groups.Contains(ConfigGroup.Geofences)), Arg.Any<CancellationToken>());
        dbContext.ChangeTracker.Clear();
        (await dbContext.Geofences.Select(entity => entity.Id).ToListAsync()).Should().Equal(office.Id);
        (await dbContext.UserGeofenceSignals.ToListAsync()).Should().ContainSingle()
            .Which.Should().Match<UserGeofenceSignal>(row => row.UserId == other.Id && row.GeofenceId == office.Id);
    }

    [Fact]
    public async Task DeleteUserAsync_removes_the_presence_devices_of_the_user_only()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DeleteUserAsync_removes_the_presence_devices_of_the_user_only));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var other = await CreateUserAsync(dbContext, "other", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var memberPhone = AddPresenceDevice(dbContext, member.Id, clock.UtcNow);
        var otherPhone = AddPresenceDevice(dbContext, other.Id, clock.UtcNow);
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext);

        await service.DeleteUserAsync(admin.Id, member.Id);

        dbContext.ChangeTracker.Clear();
        (await dbContext.LogicalDevices.Where(device => device.Id == memberPhone || device.Id == otherPhone).Select(device => device.Id).ToListAsync())
            .Should().Equal(otherPhone);
        (await dbContext.UserPresenceDevices.Select(row => row.UserId).ToListAsync()).Should().Equal(other.Id);
    }

    [Fact]
    public async Task DeleteUserAsync_removes_the_personal_dashboards_of_the_user_only()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DeleteUserAsync_removes_the_personal_dashboards_of_the_user_only));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var other = await CreateUserAsync(dbContext, "other", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var kept = new UserDashboard(Guid.NewGuid(), other.Id, "Theirs", "{}", 0, clock.UtcNow);
        dbContext.UserDashboards.AddRange(new UserDashboard(Guid.NewGuid(), member.Id, "Mine", "{}", 0, clock.UtcNow), kept);
        await dbContext.SaveChangesAsync();
        dbContext.ChangeTracker.Clear();
        var service = CreateService(dbContext);

        await service.DeleteUserAsync(admin.Id, member.Id);

        (await dbContext.UserDashboards.AsNoTracking().Select(dashboard => dashboard.Id).ToListAsync()).Should().Equal(kept.Id);
    }

    private static Guid AddPresenceDevice(ReeveDbContext dbContext, Guid userId, DateTimeOffset now)
    {
        var source = new DeviceSource(SeedIds.SystemPluginInstanceId, $"phone_{userId}_default", nameof(DeviceKind.Phone), null, now);
        var device = new LogicalDevice(Guid.NewGuid(), nameof(DeviceKind.Phone), "Phone", null, source, now);
        dbContext.LogicalDevices.Add(device);
        dbContext.UserPresenceDevices.Add(new UserPresenceDevice(device.Id, userId, DeviceKind.Phone, null));
        return device.Id;
    }

    [Fact]
    public async Task DeleteUserAsync_publishes_user_hint_after_delete_commit()
    {
        var commits = new CommitTrackingInterceptor();
        using var dbContext = TestDbContextFactory.Create(nameof(DeleteUserAsync_publishes_user_hint_after_delete_commit), interceptors: [commits]);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        commits.Reset();
        var sessionStore = Substitute.For<ISessionStore>();
        sessionStore.AnnounceUserSessionsEndedAsync(member.Id).Returns(_ =>
        {
            commits.CommittedTransactions.Should().BeGreaterThan(0);
            dbContext.Users.Should().NotContain(x => x.Id == member.Id);
            return Task.CompletedTask;
        });
        var service = CreateService(dbContext, sessionStore: sessionStore);

        await service.DeleteUserAsync(admin.Id, member.Id);

        await sessionStore.Received(1).AnnounceUserSessionsEndedAsync(member.Id);
    }

    [Fact]
    public async Task DeleteUserAsync_does_not_publish_when_the_delete_commit_fails()
    {
        var failure = new FailNextSaveInterceptor();
        using var dbContext = TestDbContextFactory.Create(nameof(DeleteUserAsync_does_not_publish_when_the_delete_commit_fails), interceptors: [failure]);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var sessionStore = Substitute.For<ISessionStore>();
        var service = CreateService(dbContext, sessionStore: sessionStore);
        failure.FailNext = true;

        var action = () => service.DeleteUserAsync(admin.Id, member.Id);
        await action.Should().ThrowAsync<InvalidOperationException>();

        await sessionStore.DidNotReceive().AnnounceUserSessionsEndedAsync(Arg.Any<Guid>());
    }

    [Fact]
    public async Task DeleteUserAsync_throws_when_deleting_the_last_administrator()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DeleteUserAsync_throws_when_deleting_the_last_administrator));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var service = CreateService(dbContext);

        var action = () => service.DeleteUserAsync(Guid.NewGuid(), admin.Id);

        await action.Should().ThrowAsync<LastAdministratorException>();
    }

    [Fact]
    public async Task DeleteUserAsync_throws_when_deleting_self()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DeleteUserAsync_throws_when_deleting_self));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var service = CreateService(dbContext);

        var action = () => service.DeleteUserAsync(admin.Id, admin.Id);

        await action.Should().ThrowAsync<CannotDeleteSelfException>();
    }

    [Fact]
    public async Task DeleteUserAsync_deletes_the_old_flagged_account_once_a_second_flagged_one_exists()
    {
        var dbName = nameof(DeleteUserAsync_deletes_the_old_flagged_account_once_a_second_flagged_one_exists);
        using var dbContext = TestDbContextFactory.Create(dbName, interceptors: [new BuiltInAdministratorGuardInterceptor()]);
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var old = await CreateBuiltInAdministratorAsync(dbContext, clock.UtcNow);
        var replacement = new User(Guid.NewGuid(), "newadmin", "New Admin", "newadmin@example.com", UserStatus.Active, true);
        dbContext.Users.Add(replacement);
        dbContext.UserRoles.Add(new UserRole(replacement.Id, SeedIds.AdministratorRoleId, clock.UtcNow));
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext);

        await service.DeleteUserAsync(Guid.NewGuid(), old.Id);

        using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
        (await fresh.Users.AnyAsync(u => u.Id == old.Id)).Should().BeFalse();
        (await fresh.Users.AnyAsync(u => u.Id == replacement.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task GetRolesAsync_returns_all_roles_including_system_roles()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetRolesAsync_returns_all_roles_including_system_roles));
        var service = CreateService(dbContext);

        var result = await service.GetRolesAsync(Guid.NewGuid());

        result.Should().NotBeEmpty();
        result.Should().Contain(r => r.IsSystem);
    }

    [Fact]
    public async Task DeleteRoleAsync_deletes_a_non_system_role()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DeleteRoleAsync_deletes_a_non_system_role));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var service = CreateService(dbContext);
        var created = await service.CreateRoleAsync(admin.Id, new CreateAdminRoleRequest("TempRole", "Temporary", []));

        await service.DeleteRoleAsync(admin.Id, created.Id);

        dbContext.Roles.Should().NotContain(r => r.Id == created.Id);
        dbContext.AuditEntries.Should().Contain(e => e.EventType == "admin.roles.deleted");
    }

    [Fact]
    public async Task DeleteRoleAsync_throws_when_trying_to_delete_a_system_role()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DeleteRoleAsync_throws_when_trying_to_delete_a_system_role));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var service = CreateService(dbContext);

        var action = () => service.DeleteRoleAsync(admin.Id, SeedIds.AdministratorRoleId);

        await action.Should().ThrowAsync<DeleteRoleNotAllowedException>();
    }

    [Fact]
    public async Task UpdateUserRolesAsync_updates_user_roles_and_creates_audit_entry()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserRolesAsync_updates_user_roles_and_creates_audit_entry));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, clock.UtcNow);
        var service = CreateService(dbContext);

        var response = await service.UpdateUserRolesAsync(admin.Id, member.Id, new UpdateUserRolesRequest([SeedIds.AdministratorRoleId]));

        response.RoleIds.Should().Contain(SeedIds.AdministratorRoleId);
        dbContext.AuditEntries.Should().Contain(e => e.EventType == "admin.user_roles.updated");
    }

    [Fact]
    public async Task GetPermissionsAsync_returns_all_permission_codes()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetPermissionsAsync_returns_all_permission_codes));
        var service = CreateService(dbContext);

        var result = await service.GetPermissionsAsync(Guid.NewGuid());

        result.Should().NotBeEmpty();
        result.Select(p => p.Code).Should().Contain("devices.view");
    }

    [Fact]
    public async Task GetAuditEntriesAsync_returns_audit_entries_ordered_by_date_descending()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetAuditEntriesAsync_returns_audit_entries_ordered_by_date_descending));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, clock.UtcNow);
        var service = CreateService(dbContext);
        await service.CreateRoleAsync(admin.Id, new CreateAdminRoleRequest("RoleA", "desc", []));
        await service.CreateRoleAsync(admin.Id, new CreateAdminRoleRequest("RoleB", "desc", []));

        var result = await service.GetAuditEntriesAsync(admin.Id, new AuditLogFilter(), new PaginationOptions());

        result.Entries.Should().NotBeEmpty();
        result.Entries.Select(e => e.CreatedAtUtc).Should().BeInDescendingOrder();
    }

    [Fact]
    public async Task GetAuditEntriesAsync_names_the_actor_and_leaves_a_deleted_one_unnamed()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetAuditEntriesAsync_names_the_actor_and_leaves_a_deleted_one_unnamed));
        var now = DateTimeOffset.UtcNow;
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, now);
        var deletedUserId = Guid.NewGuid();
        dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), admin.Id, "test.named", "test", "named", null, now));
        dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), deletedUserId, "test.deleted", "test", "deleted", null, now));
        dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), null, "test.system", "test", "system", null, now));
        await dbContext.SaveChangesAsync();

        var result = await CreateService(dbContext).GetAuditEntriesAsync(admin.Id, new AuditLogFilter(Scope: "test"), new PaginationOptions());

        result.Entries.Single(e => e.EventType == "test.named").UserDisplayName.Should().Be(admin.DisplayName);
        result.Entries.Single(e => e.EventType == "test.deleted").UserDisplayName.Should().BeNull();
        result.Entries.Single(e => e.EventType == "test.system").UserDisplayName.Should().BeNull();
    }

    [Fact]
    public async Task GetAuditFacetsAsync_returns_the_distinct_values_in_the_window()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetAuditFacetsAsync_returns_the_distinct_values_in_the_window));
        var now = DateTimeOffset.UtcNow;
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, now);
        var deletedUserId = Guid.NewGuid();
        dbContext.AuditEntries.AddRange(
            new AuditEntry(Guid.NewGuid(), admin.Id, "facet.one", "facet-a", "d", null, now),
            new AuditEntry(Guid.NewGuid(), admin.Id, "facet.one", "facet-a", "d", null, now.AddSeconds(1)),
            new AuditEntry(Guid.NewGuid(), deletedUserId, "facet.two", "facet-b", "d", null, now),
            new AuditEntry(Guid.NewGuid(), null, "facet.three", "facet-b", "d", null, now),
            new AuditEntry(Guid.NewGuid(), admin.Id, "facet.outside", "facet-outside", "d", null, now.AddDays(-30)));
        await dbContext.SaveChangesAsync();

        var result = await CreateService(dbContext).GetAuditFacetsAsync(
            admin.Id, new AuditFacetsFilter(FromUtc: now.AddDays(-1)));

        result.EventTypes.Where(t => t.StartsWith("facet.")).Should().BeEquivalentTo(["facet.one", "facet.two", "facet.three"]);
        result.Scopes.Where(t => t.StartsWith("facet-")).Should().BeEquivalentTo(["facet-a", "facet-b"]);
        result.Actors.Should().ContainSingle(a => a.Id == admin.Id && a.DisplayName == admin.DisplayName);
        result.Actors.Should().ContainSingle(a => a.Id == deletedUserId && a.DisplayName == null);
    }

    [Fact]
    public async Task GetAuditFacetsAsync_is_refused_without_audit_view()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetAuditFacetsAsync_is_refused_without_audit_view));
        var authService = Substitute.For<IAuthorizationService>();
        authService.EnsurePermissionAsync(Arg.Any<Guid>(), "audit.view", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException("audit.view")));

        var act = () => CreateService(dbContext, authService).GetAuditFacetsAsync(Guid.NewGuid(), new AuditFacetsFilter());

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    private static async Task<Guid> SeedRoleWithPermissionsAsync(ReeveDbContext dbContext, string roleName, bool isSystem, params string[] permissionCodes)
    {
        var role = new Role(Guid.NewGuid(), roleName, roleName, isSystem);
        dbContext.Roles.Add(role);
        foreach (var code in permissionCodes)
        {
            var permission = await dbContext.Permissions.FirstOrDefaultAsync(p => p.Code == code);
            if (permission is null)
            {
                permission = new Permission(Guid.NewGuid(), code, code, code, false);
                dbContext.Permissions.Add(permission);
            }

            dbContext.RolePermissions.Add(new RolePermission(role.Id, permission.Id));
        }

        await dbContext.SaveChangesAsync();
        return role.Id;
    }

    [Fact(DisplayName = "non-admin roles.manage holder cannot create a role with a permission it does not hold")]
    public async Task CreateRole_byNonAdmin_withUnheldPermission_throws()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateRole_byNonAdmin_withUnheldPermission_throws));
        var now = DateTimeOffset.UtcNow;
        var actorRoleId = await SeedRoleWithPermissionsAsync(dbContext, "custom-roles-manager", isSystem: false, "roles.manage", "p.allowed");
        var actor = await CreateUserAsync(dbContext, "non-admin-actor", actorRoleId, now);
        await SeedRoleWithPermissionsAsync(dbContext, "ensure-forbidden-exists", isSystem: false, "p.forbidden");

        var authService = Substitute.For<IAuthorizationService>();
        authService.GetPermissionCodesAsync(actor.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { "roles.manage", "p.allowed" });
        var service = CreateService(dbContext, authService);

        var act = async () => await service.CreateRoleAsync(actor.Id, new CreateAdminRoleRequest("escalated", "x", new[] { "p.forbidden" }));

        await act.Should().ThrowAsync<RoleEscalationNotAllowedException>();
    }

    [Fact(DisplayName = "non-admin roles.manage holder CAN create a role with permissions it holds")]
    public async Task CreateRole_byNonAdmin_withHeldPermissions_succeeds()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateRole_byNonAdmin_withHeldPermissions_succeeds));
        var now = DateTimeOffset.UtcNow;
        var actorRoleId = await SeedRoleWithPermissionsAsync(dbContext, "custom-roles-manager", isSystem: false, "roles.manage", "p.allowed");
        var actor = await CreateUserAsync(dbContext, "non-admin-actor", actorRoleId, now);

        var authService = Substitute.For<IAuthorizationService>();
        authService.GetPermissionCodesAsync(actor.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { "roles.manage", "p.allowed" });
        authService.GetGrantablePermissionCodesAsync(actor.Id, Arg.Any<CancellationToken>())
            .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "roles.manage", "p.allowed" });
        var service = CreateService(dbContext, authService);

        var result = await service.CreateRoleAsync(actor.Id, new CreateAdminRoleRequest("within-scope", "x", new[] { "p.allowed" }));

        result.Should().NotBeNull();
    }

    [Fact(DisplayName = "system admin is exempt — can create a role with any permission")]
    public async Task CreateRole_bySystemAdmin_withAnyPermission_succeeds()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateRole_bySystemAdmin_withAnyPermission_succeeds));
        var now = DateTimeOffset.UtcNow;
        var adminRoleId = await SeedRoleWithPermissionsAsync(dbContext, "system-admin", isSystem: true, "roles.manage");
        var admin = await CreateUserAsync(dbContext, "system-admin-actor", adminRoleId, now);
        await SeedRoleWithPermissionsAsync(dbContext, "ensure-forbidden-exists", isSystem: false, "p.forbidden");

        var authService = Substitute.For<IAuthorizationService>();
        authService.GetPermissionCodesAsync(admin.Id, Arg.Any<CancellationToken>()).Returns(new[] { "roles.manage" });
        authService.GetGrantablePermissionCodesAsync(admin.Id, Arg.Any<CancellationToken>())
            .Returns((IReadOnlySet<string>?)null);
        var service = CreateService(dbContext, authService);

        var result = await service.CreateRoleAsync(admin.Id, new CreateAdminRoleRequest("high-priv", "x", new[] { "p.forbidden" }));

        result.Should().NotBeNull();
    }

    [Fact(DisplayName = "non-admin roles.manage holder cannot GRANT a role conferring an unheld permission")]
    public async Task UpdateUserRoles_byNonAdmin_grantingPowerfulRole_throws()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserRoles_byNonAdmin_grantingPowerfulRole_throws));
        var now = DateTimeOffset.UtcNow;
        var actorRoleId = await SeedRoleWithPermissionsAsync(dbContext, "custom-roles-manager", isSystem: false, "roles.manage");
        var actor = await CreateUserAsync(dbContext, "non-admin-actor", actorRoleId, now);
        var target = await CreateUserAsync(dbContext, "target-user", actorRoleId, now);
        var powerfulRoleId = await SeedRoleWithPermissionsAsync(dbContext, "powerful", isSystem: false, "p.forbidden");

        var authService = Substitute.For<IAuthorizationService>();
        authService.GetPermissionCodesAsync(actor.Id, Arg.Any<CancellationToken>()).Returns(new[] { "roles.manage" });
        var service = CreateService(dbContext, authService);

        var act = async () => await service.UpdateUserRolesAsync(actor.Id, target.Id, new UpdateUserRolesRequest(new[] { actorRoleId, powerfulRoleId }));

        await act.Should().ThrowAsync<RoleEscalationNotAllowedException>();
    }

    [Fact(DisplayName = "disabling a user purges their sessions")]
    public async Task UpdateUser_disabling_purgesSessions()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUser_disabling_purgesSessions));
        var now = DateTimeOffset.UtcNow;
        var memberRoleId = await SeedRoleWithPermissionsAsync(dbContext, "member", isSystem: false, "devices.view");
        var target = await CreateUserAsync(dbContext, "to-disable", memberRoleId, now);

        var sessionStore = Substitute.For<ISessionStore>();
        var service = CreateService(dbContext, authService: null, sessionStore: sessionStore);

        await service.UpdateUserAsync(Guid.NewGuid(), target.Id,
            new UpdateAdminUserRequest("To Disable", "to-disable@example.com", "Disabled", null));

        await sessionStore.Received(1).AnnounceUserSessionsEndedAsync(target.Id);
    }

    [Fact(DisplayName = "keeping a user Active does NOT purge sessions")]
    public async Task UpdateUser_stayingActive_doesNotPurgeSessions()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUser_stayingActive_doesNotPurgeSessions));
        var now = DateTimeOffset.UtcNow;
        var memberRoleId = await SeedRoleWithPermissionsAsync(dbContext, "member", isSystem: false, "devices.view");
        var target = await CreateUserAsync(dbContext, "stay-active", memberRoleId, now);

        var sessionStore = Substitute.For<ISessionStore>();
        var service = CreateService(dbContext, authService: null, sessionStore: sessionStore);

        await service.UpdateUserAsync(Guid.NewGuid(), target.Id,
            new UpdateAdminUserRequest("Stay Active", "stay-active@example.com", "Active", null));

        await sessionStore.DidNotReceive().AnnounceUserSessionsEndedAsync(Arg.Any<Guid>());
    }

    [Fact(DisplayName = "deleting a user purges their sessions")]
    public async Task DeleteUser_purgesSessions()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DeleteUser_purgesSessions));
        var now = DateTimeOffset.UtcNow;
        var memberRoleId = await SeedRoleWithPermissionsAsync(dbContext, "member", isSystem: false, "devices.view");
        var target = await CreateUserAsync(dbContext, "to-delete", memberRoleId, now);

        var sessionStore = Substitute.For<ISessionStore>();
        var service = CreateService(dbContext, authService: null, sessionStore: sessionStore);

        await service.DeleteUserAsync(Guid.NewGuid(), target.Id);

        await sessionStore.Received(1).AnnounceUserSessionsEndedAsync(target.Id);
    }

    [Fact(DisplayName = "changing a user's roles purges their sessions (stale claim snapshot)")]
    public async Task UpdateUserRoles_purgesTargetSessions()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserRoles_purgesTargetSessions));
        var now = DateTimeOffset.UtcNow;
        var member = await CreateUserAsync(dbContext, "role-change-target", SeedIds.HouseholdMemberRoleId, now);

        var sessionStore = Substitute.For<ISessionStore>();
        var service = CreateService(dbContext, authService: null, sessionStore: sessionStore);

        await service.UpdateUserRolesAsync(Guid.NewGuid(), member.Id, new UpdateUserRolesRequest([SeedIds.AdministratorRoleId]));

        await sessionStore.Received(1).AnnounceUserSessionsEndedAsync(member.Id);
    }

    [Fact(DisplayName = "changing a role's permissions purges every member's sessions")]
    public async Task UpdateRole_changingPermissions_purgesMembersSessions()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateRole_changingPermissions_purgesMembersSessions));
        var now = DateTimeOffset.UtcNow;
        var roleId = await SeedRoleWithPermissionsAsync(dbContext, "perm-shift", isSystem: false, "p.one", "p.two");
        var member = await CreateUserAsync(dbContext, "perm-shift-member", roleId, now);

        var sessionStore = Substitute.For<ISessionStore>();
        var service = CreateService(dbContext, authService: null, sessionStore: sessionStore);

        await service.UpdateRoleAsync(Guid.NewGuid(), roleId, new UpdateAdminRoleRequest("perm-shift", "x", new[] { "p.one" }));

        await sessionStore.Received(1).AnnounceUserSessionsEndedAsync(member.Id);
    }

    [Fact(DisplayName = "a name/description-only role edit (no permission change) does NOT purge sessions")]
    public async Task UpdateRole_nameOnly_doesNotPurgeSessions()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateRole_nameOnly_doesNotPurgeSessions));
        var now = DateTimeOffset.UtcNow;
        var roleId = await SeedRoleWithPermissionsAsync(dbContext, "rename-me", isSystem: false, "p.one");
        await CreateUserAsync(dbContext, "rename-member", roleId, now);

        var sessionStore = Substitute.For<ISessionStore>();
        var service = CreateService(dbContext, authService: null, sessionStore: sessionStore);

        await service.UpdateRoleAsync(Guid.NewGuid(), roleId, new UpdateAdminRoleRequest("renamed", "new desc", new[] { "p.one" }));

        await sessionStore.DidNotReceive().AnnounceUserSessionsEndedAsync(Arg.Any<Guid>());
    }

    [Fact(DisplayName = "non-admin cannot ADD a permission it does not hold to an existing role")]
    public async Task UpdateRole_byNonAdmin_addingUnheldPermission_throws()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateRole_byNonAdmin_addingUnheldPermission_throws));
        var now = DateTimeOffset.UtcNow;
        var actorRoleId = await SeedRoleWithPermissionsAsync(dbContext, "custom-roles-manager", isSystem: false, "roles.manage", "p.existing");
        var actor = await CreateUserAsync(dbContext, "non-admin-actor", actorRoleId, now);
        var targetRoleId = await SeedRoleWithPermissionsAsync(dbContext, "editable", isSystem: false, "p.existing");
        await SeedRoleWithPermissionsAsync(dbContext, "ensure-forbidden-exists", isSystem: false, "p.forbidden");

        var authService = Substitute.For<IAuthorizationService>();
        authService.GetPermissionCodesAsync(actor.Id, Arg.Any<CancellationToken>()).Returns(new[] { "roles.manage", "p.existing" });
        var service = CreateService(dbContext, authService);

        var act = async () => await service.UpdateRoleAsync(actor.Id, targetRoleId, new UpdateAdminRoleRequest("editable", "x", new[] { "p.existing", "p.forbidden" }));

        await act.Should().ThrowAsync<RoleEscalationNotAllowedException>();
    }

    [Fact]
    public async Task UpdateRole_by_a_non_admin_is_refused_for_a_role_holding_a_permission_it_cannot_grant()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateRole_by_a_non_admin_is_refused_for_a_role_holding_a_permission_it_cannot_grant));
        var now = DateTimeOffset.UtcNow;
        var actorRoleId = await SeedRoleWithPermissionsAsync(dbContext, "custom-roles-manager", isSystem: false, "roles.manage");
        var actor = await CreateUserAsync(dbContext, "non-admin-actor", actorRoleId, now);
        var powerRoleId = await SeedRoleWithPermissionsAsync(dbContext, "power-users", isSystem: false, "p.beyond");
        var holder = await CreateUserAsync(dbContext, "power-user", powerRoleId, now);

        var authService = Substitute.For<IAuthorizationService>();
        authService.GetPermissionCodesAsync(actor.Id, Arg.Any<CancellationToken>()).Returns(new[] { "roles.manage" });
        authService.GetGrantablePermissionCodesAsync(actor.Id, Arg.Any<CancellationToken>())
            .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "roles.manage" });
        var sessionStore = Substitute.For<ISessionStore>();
        var service = CreateService(dbContext, authService, sessionStore);

        var act = async () => await service.UpdateRoleAsync(actor.Id, powerRoleId, new UpdateAdminRoleRequest("power-users", "x", Array.Empty<string>()));

        await act.Should().ThrowAsync<RoleEscalationNotAllowedException>();
        dbContext.ChangeTracker.Clear();
        (await dbContext.RolePermissions.CountAsync(rp => rp.RoleId == powerRoleId)).Should().Be(1);
        await sessionStore.DidNotReceive().AnnounceUserSessionsEndedAsync(holder.Id);
    }

    [Fact]
    public async Task UpdateRole_by_a_non_admin_succeeds_for_a_role_within_its_grantable_set()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateRole_by_a_non_admin_succeeds_for_a_role_within_its_grantable_set));
        var now = DateTimeOffset.UtcNow;
        var actorRoleId = await SeedRoleWithPermissionsAsync(dbContext, "custom-roles-manager", isSystem: false, "roles.manage", "p.existing");
        var actor = await CreateUserAsync(dbContext, "non-admin-actor", actorRoleId, now);
        var targetRoleId = await SeedRoleWithPermissionsAsync(dbContext, "editable", isSystem: false, "p.existing");

        var authService = Substitute.For<IAuthorizationService>();
        authService.GetPermissionCodesAsync(actor.Id, Arg.Any<CancellationToken>()).Returns(new[] { "roles.manage", "p.existing" });
        authService.GetGrantablePermissionCodesAsync(actor.Id, Arg.Any<CancellationToken>())
            .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "roles.manage", "p.existing" });
        var service = CreateService(dbContext, authService);

        var result = await service.UpdateRoleAsync(actor.Id, targetRoleId, new UpdateAdminRoleRequest("renamed", "x", Array.Empty<string>()));

        result.Name.Should().Be("renamed");
        result.PermissionCodes.Should().BeEmpty();
    }

    [Fact(DisplayName = "non-admin users.manage holder cannot CREATE a user carrying an unheld-permission role")]
    public async Task CreateUser_byNonAdmin_withPowerfulRole_throws()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateUser_byNonAdmin_withPowerfulRole_throws));
        var now = DateTimeOffset.UtcNow;
        var actorRoleId = await SeedRoleWithPermissionsAsync(dbContext, "custom-users-manager", isSystem: false, "users.manage");
        var actor = await CreateUserAsync(dbContext, "non-admin-actor", actorRoleId, now);
        var powerfulRoleId = await SeedRoleWithPermissionsAsync(dbContext, "powerful", isSystem: false, "p.forbidden");

        var authService = Substitute.For<IAuthorizationService>();
        authService.GetPermissionCodesAsync(actor.Id, Arg.Any<CancellationToken>()).Returns(new[] { "users.manage" });
        var service = CreateService(dbContext, authService);

        var act = async () => await service.CreateUserAsync(actor.Id,
            new CreateAdminUserRequest("new-admin", "New Admin", "new-admin@example.com", "Active", "Str0ng!Passw0rd#", new[] { powerfulRoleId }));

        await act.Should().ThrowAsync<RoleEscalationNotAllowedException>();
    }

    [Fact(DisplayName = "system admin CAN create a user with any role")]
    public async Task CreateUser_bySystemAdmin_withPowerfulRole_succeeds()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(CreateUser_bySystemAdmin_withPowerfulRole_succeeds));
        var now = DateTimeOffset.UtcNow;
        var adminRoleId = await SeedRoleWithPermissionsAsync(dbContext, "system-admin", isSystem: true, "users.manage");
        var admin = await CreateUserAsync(dbContext, "system-admin-actor", adminRoleId, now);
        var powerfulRoleId = await SeedRoleWithPermissionsAsync(dbContext, "powerful", isSystem: false, "p.forbidden");

        var authService = Substitute.For<IAuthorizationService>();
        authService.GetPermissionCodesAsync(admin.Id, Arg.Any<CancellationToken>()).Returns(new[] { "users.manage" });
        authService.GetGrantablePermissionCodesAsync(admin.Id, Arg.Any<CancellationToken>())
            .Returns((IReadOnlySet<string>?)null);
        var service = CreateService(dbContext, authService);

        var result = await service.CreateUserAsync(admin.Id,
            new CreateAdminUserRequest("new-priv-user", "New Priv", "new-priv@example.com", "Active", "Str0ng!Passw0rd#", new[] { powerfulRoleId }));

        result.Should().NotBeNull();
    }

    private static async Task<(AdministrationService Service, User ABroad, User SysAdmin, User UView)> SetupTierGuardAsync(ReeveDbContext dbContext)
    {
        var now = DateTimeOffset.UtcNow;
        var aBroadRoleId = await SeedRoleWithPermissionsAsync(dbContext, "a-broad-users-manager", isSystem: false, "users.manage");
        var aBroad = await CreateUserAsync(dbContext, "a_broad", aBroadRoleId, now);
        var sysAdmin = await CreateUserAsync(dbContext, "sysadmin", SeedIds.AdministratorRoleId, now);
        var uView = await CreateUserAsync(dbContext, "u_view", SeedIds.HouseholdMemberRoleId, now);
        var authService = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), new TestClock(now));
        var service = CreateService(dbContext, authService);
        dbContext.ClearBoth();
        return (service, aBroad, sysAdmin, uView);
    }

    [Fact(DisplayName = "a_broad cannot READ a system-admin's device access (403)")]
    public async Task GetUserDeviceAccess_byNonAdmin_onSystemAdmin_throws()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetUserDeviceAccess_byNonAdmin_onSystemAdmin_throws));
        var (service, aBroad, sysAdmin, _) = await SetupTierGuardAsync(dbContext);

        var act = async () => await service.GetUserDeviceAccessAsync(aBroad.Id, sysAdmin.Id);

        await act.Should().ThrowAsync<UserManagementForbiddenException>();
    }

    [Fact(DisplayName = "a_broad CAN read a lower peer's device access (200)")]
    public async Task GetUserDeviceAccess_byNonAdmin_onLowerPeer_succeeds()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetUserDeviceAccess_byNonAdmin_onLowerPeer_succeeds));
        var (service, aBroad, _, uView) = await SetupTierGuardAsync(dbContext);

        var result = await service.GetUserDeviceAccessAsync(aBroad.Id, uView.Id);

        result.Should().NotBeNull();
    }

    [Fact(DisplayName = "a_broad cannot OVERRIDE a system-admin's device access (403)")]
    public async Task UpdateUserDeviceAccess_byNonAdmin_onSystemAdmin_throws()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserDeviceAccess_byNonAdmin_onSystemAdmin_throws));
        var (service, aBroad, sysAdmin, _) = await SetupTierGuardAsync(dbContext);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "zigbee/tier-guard-update", "Lamp", "Light", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);
        await dbContext.SaveChangesAsync();

        var act = async () => await service.UpdateUserDeviceAccessAsync(aBroad.Id, sysAdmin.Id, deviceId, new UpdateUserDeviceAccessRequest("Hidden"));

        await act.Should().ThrowAsync<UserManagementForbiddenException>();
        dbContext.DeviceAccessOverrides.Should().NotContain(o => o.UserId == sysAdmin.Id);
    }

    [Fact(DisplayName = "a_broad CAN override a lower peer's device access (200)")]
    public async Task UpdateUserDeviceAccess_byNonAdmin_onLowerPeer_succeeds()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserDeviceAccess_byNonAdmin_onLowerPeer_succeeds));
        var (service, aBroad, _, uView) = await SetupTierGuardAsync(dbContext);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "zigbee/tier-guard-update-ok", "Lamp", "Light", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.UpdateUserDeviceAccessAsync(aBroad.Id, uView.Id, deviceId, new UpdateUserDeviceAccessRequest("Hidden"));

        result.Should().NotBeNull();
        result.OverrideMode.Should().Be("Hidden");
    }

    [Fact(DisplayName = "a_broad cannot READ a system-admin's device time windows (403)")]
    public async Task GetUserDeviceTimeWindows_byNonAdmin_onSystemAdmin_throws()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetUserDeviceTimeWindows_byNonAdmin_onSystemAdmin_throws));
        var (service, aBroad, sysAdmin, _) = await SetupTierGuardAsync(dbContext);

        var act = async () => await service.GetUserDeviceTimeWindowsAsync(aBroad.Id, sysAdmin.Id, Guid.NewGuid());

        await act.Should().ThrowAsync<UserManagementForbiddenException>();
    }

    [Fact(DisplayName = "a_broad CAN read a lower peer's device time windows (200)")]
    public async Task GetUserDeviceTimeWindows_byNonAdmin_onLowerPeer_succeeds()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetUserDeviceTimeWindows_byNonAdmin_onLowerPeer_succeeds));
        var (service, aBroad, _, uView) = await SetupTierGuardAsync(dbContext);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "zigbee/tier-guard-tw-read", "Lamp", "Light", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.GetUserDeviceTimeWindowsAsync(aBroad.Id, uView.Id, deviceId);

        result.Should().NotBeNull();
    }

    [Fact(DisplayName = "a_broad cannot SET a system-admin's device time windows (403)")]
    public async Task SetUserDeviceTimeWindows_byNonAdmin_onSystemAdmin_throws()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SetUserDeviceTimeWindows_byNonAdmin_onSystemAdmin_throws));
        var (service, aBroad, sysAdmin, _) = await SetupTierGuardAsync(dbContext);

        var act = async () => await service.SetUserDeviceTimeWindowsAsync(aBroad.Id, sysAdmin.Id, Guid.NewGuid(),
            new SetDeviceAccessTimeWindowsRequest([]));

        await act.Should().ThrowAsync<UserManagementForbiddenException>();
    }

    [Fact(DisplayName = "a_broad CAN set a lower peer's device time windows (200)")]
    public async Task SetUserDeviceTimeWindows_byNonAdmin_onLowerPeer_succeeds()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SetUserDeviceTimeWindows_byNonAdmin_onLowerPeer_succeeds));
        var (service, aBroad, _, uView) = await SetupTierGuardAsync(dbContext);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "zigbee/tier-guard-tw-set", "Lamp", "Light", null, DeviceAvailability.Online, DateTimeOffset.UtcNow);
        await dbContext.SaveChangesAsync();

        var result = await service.SetUserDeviceTimeWindowsAsync(aBroad.Id, uView.Id, deviceId,
            new SetDeviceAccessTimeWindowsRequest(new[] { new DeviceAccessTimeWindowRequest("Monday", "08:00", "17:00") }));

        result.Should().ContainSingle();
    }

    private static Scene AddScene(ReeveDbContext dbContext, Guid createdByUserId, string name)
    {
        var scene = new Scene(Guid.NewGuid(), name, null, null, null, true, createdByUserId, DateTimeOffset.UtcNow);
        dbContext.Scenes.Add(scene);
        return scene;
    }

    [Fact]
    public async Task UpdateUserSceneAccess_revoke_then_regrant_toggles_the_hidden_override()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserSceneAccess_revoke_then_regrant_toggles_the_hidden_override));
        var now = DateTimeOffset.UtcNow;
        await SceneControlGrant.GiveToHouseholdMembersAsync(dbContext);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, now);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, now);
        var scene = AddScene(dbContext, admin.Id, "Movie");
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext, new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), new TestClock(now)));
        dbContext.ClearBoth();

        var revoked = await service.UpdateUserSceneAccessAsync(admin.Id, member.Id, scene.Id, new UpdateUserSceneAccessRequest("Hidden"));
        revoked.OverrideMode.Should().Be("Hidden");
        revoked.CanAccess.Should().BeFalse(because: "a Hidden override revokes the member's default access");
        dbContext.SceneAccessOverrides.Should().ContainSingle(o => o.UserId == member.Id && o.SceneId == scene.Id);

        var regranted = await service.UpdateUserSceneAccessAsync(admin.Id, member.Id, scene.Id, new UpdateUserSceneAccessRequest(null));
        regranted.OverrideMode.Should().BeNull();
        regranted.CanAccess.Should().BeTrue(because: "re-granting removes the override and the member's default scene access returns");
        dbContext.SceneAccessOverrides.Should().NotContain(o => o.UserId == member.Id && o.SceneId == scene.Id);
    }

    [Fact]
    public async Task GetUserSceneAccess_lists_all_scenes_with_their_override_state()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetUserSceneAccess_lists_all_scenes_with_their_override_state));
        var now = DateTimeOffset.UtcNow;
        await SceneControlGrant.GiveToHouseholdMembersAsync(dbContext);
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, now);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, now);
        var openScene = AddScene(dbContext, admin.Id, "Goodnight");
        var revokedScene = AddScene(dbContext, admin.Id, "Movie");
        dbContext.SceneAccessOverrides.Add(new SceneAccessOverride(member.Id, revokedScene.Id, SceneAccessOverrideMode.Hidden, now));
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext, new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), new TestClock(now)));
        dbContext.ClearBoth();

        var result = await service.GetUserSceneAccessAsync(admin.Id, member.Id);

        result.Should().HaveCount(2);
        result.Single(s => s.SceneId == openScene.Id).OverrideMode.Should().BeNull();
        result.Single(s => s.SceneId == openScene.Id).CanAccess.Should().BeTrue();
        result.Single(s => s.SceneId == revokedScene.Id).OverrideMode.Should().Be("Hidden");
        result.Single(s => s.SceneId == revokedScene.Id).CanAccess.Should().BeFalse();
    }

    [Fact]
    public async Task UpdateUserSceneAccess_throws_scene_not_found_for_unknown_scene()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserSceneAccess_throws_scene_not_found_for_unknown_scene));
        var now = DateTimeOffset.UtcNow;
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, now);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, now);
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext, new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), new TestClock(now)));

        var act = async () => await service.UpdateUserSceneAccessAsync(admin.Id, member.Id, Guid.NewGuid(), new UpdateUserSceneAccessRequest("Hidden"));

        await act.Should().ThrowAsync<SceneNotFoundException>();
    }

    [Fact]
    public async Task Time_windows_whose_start_equals_their_end_are_refused_and_crossing_ones_are_kept()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Time_windows_whose_start_equals_their_end_are_refused_and_crossing_ones_are_kept));
        var now = DateTimeOffset.UtcNow;
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, now);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, now);
        var scene = AddScene(dbContext, admin.Id, "Movie");
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "zigbee/window-shape", "Lamp", "Light", null, DeviceAvailability.Online, now);
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext, new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), new TestClock(now)));

        var emptyDevice = async () => await service.SetUserDeviceTimeWindowsAsync(admin.Id, member.Id, deviceId,
            new SetDeviceAccessTimeWindowsRequest(new[] { new DeviceAccessTimeWindowRequest("Monday", "09:00", "09:00") }));
        var emptyScene = async () => await service.SetUserSceneTimeWindowsAsync(admin.Id, member.Id, scene.Id,
            new SetSceneAccessTimeWindowsRequest(new[] { new SceneAccessTimeWindowRequest("Monday", "09:00", "09:00") }));

        (await emptyDevice.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("startTime");
        (await emptyScene.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("startTime");
        dbContext.ChangeTracker.Clear();
        (await service.SetUserDeviceTimeWindowsAsync(admin.Id, member.Id, deviceId,
            new SetDeviceAccessTimeWindowsRequest(new[] { new DeviceAccessTimeWindowRequest("Sunday", "22:00", "06:00") })))
            .Should().ContainSingle().Which.EndTime.Should().Be("06:00");
        (await service.SetUserSceneTimeWindowsAsync(admin.Id, member.Id, scene.Id,
            new SetSceneAccessTimeWindowsRequest(new[] { new SceneAccessTimeWindowRequest("Sunday", "22:00", "06:00") })))
            .Should().ContainSingle().Which.EndTime.Should().Be("06:00");
    }

    [Fact]
    public async Task SetUserSceneTimeWindows_replaces_windows_and_they_round_trip()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SetUserSceneTimeWindows_replaces_windows_and_they_round_trip));
        var now = DateTimeOffset.UtcNow;
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, now);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, now);
        var scene = AddScene(dbContext, admin.Id, "Movie");
        await dbContext.SaveChangesAsync();
        var service = CreateService(dbContext, new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), new TestClock(now)));
        dbContext.ClearBoth();

        var set = await service.SetUserSceneTimeWindowsAsync(admin.Id, member.Id, scene.Id,
            new SetSceneAccessTimeWindowsRequest(new[] { new SceneAccessTimeWindowRequest("Saturday", "19:00", "23:00") }));

        set.Should().ContainSingle();
        set.Single().DayOfWeek.Should().Be("Saturday");
        set.Single().StartTime.Should().Be("19:00");

        var fetched = await service.GetUserSceneTimeWindowsAsync(admin.Id, member.Id, scene.Id);
        fetched.Should().ContainSingle();
        fetched.Single().EndTime.Should().Be("23:00");
    }

    [Fact(DisplayName = "a_broad cannot revoke a system-admin's scene access (403)")]
    public async Task UpdateUserSceneAccess_byNonAdmin_onSystemAdmin_throws()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(UpdateUserSceneAccess_byNonAdmin_onSystemAdmin_throws));
        var (service, aBroad, sysAdmin, _) = await SetupTierGuardAsync(dbContext);
        var scene = AddScene(dbContext, sysAdmin.Id, "Movie");
        await dbContext.SaveChangesAsync();
        dbContext.ClearBoth();

        var act = async () => await service.UpdateUserSceneAccessAsync(aBroad.Id, sysAdmin.Id, scene.Id, new UpdateUserSceneAccessRequest("Hidden"));

        await act.Should().ThrowAsync<UserManagementForbiddenException>();
        dbContext.SceneAccessOverrides.Should().NotContain(o => o.UserId == sysAdmin.Id);
    }

    [Theory]
    [InlineData("Camera", 2)]
    [InlineData("Light", 0)]
    public async Task Device_access_writes_on_a_camera_end_the_users_open_streams(string deviceType, int expectedHints)
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Device_access_writes_on_a_camera_end_the_users_open_streams) + deviceType);
        var now = DateTimeOffset.UtcNow;
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, now);
        var member = await CreateUserAsync(dbContext, "member", SeedIds.HouseholdMemberRoleId, now);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, $"zigbee/stream-end-{deviceType}", "Device", deviceType, null, DeviceAvailability.Online, now);
        await dbContext.SaveChangesAsync();
        var revocations = Substitute.For<IHubCredentialRevocationNotifier>();
        var service = CreateService(dbContext, new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), new TestClock(now)), revocations: revocations);

        await service.UpdateUserDeviceAccessAsync(admin.Id, member.Id, deviceId, new UpdateUserDeviceAccessRequest("Hidden"));
        await service.SetUserDeviceTimeWindowsAsync(admin.Id, member.Id, deviceId,
            new SetDeviceAccessTimeWindowsRequest(new[] { new DeviceAccessTimeWindowRequest("Monday", "08:00", "17:00") }));

        await revocations.Received(expectedHints).RevokeUserAsync(member.Id, Arg.Any<CancellationToken>());
        await revocations.DidNotReceive().RevokeUserAsync(admin.Id, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("password")]
    [InlineData("role permissions")]
    [InlineData("user roles")]
    [InlineData("unlink identity")]
    public async Task A_change_whose_sessions_cannot_be_ended_is_not_made_and_nothing_is_announced(string change)
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_change_whose_sessions_cannot_be_ended_is_not_made_and_nothing_is_announced) + change);
        var home = await SeedSignedInMemberAsync(dbContext);
        await RefusingTrigger.RefuseAsync(dbContext, "DELETE", "auth.user_sessions");
        var sessionStore = Substitute.For<ISessionStore>();
        var service = CreateService(dbContext, sessionStore: sessionStore);

        await RefusingTrigger.ShouldBeRefusedAsync(() => ChangeAsync(service, home, change));

        dbContext.ChangeTracker.Clear();
        (await dbContext.Users.SingleAsync(user => user.Id == home.MemberId)).Status.Should().Be(UserStatus.Active);
        (await dbContext.LocalCredentials.AnyAsync(credential => credential.UserId == home.MemberId)).Should().BeFalse();
        (await dbContext.RolePermissions.CountAsync(grant => grant.RoleId == home.RoleId)).Should().Be(2);
        (await dbContext.UserRoles.Where(held => held.UserId == home.MemberId).Select(held => held.RoleId).ToListAsync())
            .Should().Equal(home.RoleId);
        (await dbContext.ExternalIdentityLinks.AnyAsync(link => link.Id == home.LinkId)).Should().BeTrue();
        (await dbContext.UserSessions.CountAsync()).Should().Be(2);
        await sessionStore.DidNotReceive().AnnounceUserSessionsEndedAsync(Arg.Any<Guid>());
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("password")]
    [InlineData("role permissions")]
    [InlineData("user roles")]
    [InlineData("unlink identity")]
    [InlineData("delete")]
    public async Task A_change_that_ends_sessions_removes_the_members_rows_and_announces_them_once(string change)
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_change_that_ends_sessions_removes_the_members_rows_and_announces_them_once) + change);
        var home = await SeedSignedInMemberAsync(dbContext);
        var sessionStore = Substitute.For<ISessionStore>();
        var service = CreateService(dbContext, sessionStore: sessionStore);

        await ChangeAsync(service, home, change);

        dbContext.ChangeTracker.Clear();
        (await dbContext.UserSessions.Select(session => session.UserId).ToListAsync()).Should().Equal(home.AdminId);
        await sessionStore.Received(1).AnnounceUserSessionsEndedAsync(home.MemberId);
        await sessionStore.DidNotReceive().AnnounceUserSessionsEndedAsync(home.AdminId);
    }

    private sealed record SignedInHome(Guid AdminId, Guid MemberId, Guid RoleId, Guid LinkId);

    private static async Task<SignedInHome> SeedSignedInMemberAsync(ReeveDbContext dbContext)
    {
        var now = DateTimeOffset.UtcNow;
        var admin = await CreateUserAsync(dbContext, "admin", SeedIds.AdministratorRoleId, now);
        var roleId = await SeedRoleWithPermissionsAsync(dbContext, "signed-in", isSystem: false, "p.one", "p.two");
        var member = await CreateUserAsync(dbContext, "member", roleId, now);
        var link = new ExternalIdentityLink(Guid.NewGuid(), member.Id, "https://idp.example.com/", "subject-1", "Authentik", now);
        dbContext.ExternalIdentityLinks.Add(link);
        foreach (var user in new[] { admin, member })
        {
            dbContext.UserSessions.Add(new UserSession
            {
                Key = Guid.NewGuid().ToString("N"),
                UserId = user.Id,
                UserName = user.UserName,
                CreatedAt = now,
                ExpiresAt = now.AddDays(1),
            });
        }

        await dbContext.SaveChangesAsync();
        return new SignedInHome(admin.Id, member.Id, roleId, link.Id);
    }

    private static Task ChangeAsync(AdministrationService service, SignedInHome home, string change) => change switch
    {
        "disable" => service.UpdateUserAsync(home.AdminId, home.MemberId, new UpdateAdminUserRequest("member", null, "Disabled", null)),
        "password" => service.UpdateUserAsync(home.AdminId, home.MemberId, new UpdateAdminUserRequest("member", null, "Active", "Pa55!word-new")),
        "role permissions" => service.UpdateRoleAsync(home.AdminId, home.RoleId, new UpdateAdminRoleRequest("signed-in", "x", ["p.one"])),
        "user roles" => service.UpdateUserRolesAsync(home.AdminId, home.MemberId, new UpdateUserRolesRequest([SeedIds.HouseholdMemberRoleId])),
        "unlink identity" => service.UnlinkExternalIdentityAsync(home.AdminId, home.MemberId, home.LinkId),
        "delete" => service.DeleteUserAsync(home.AdminId, home.MemberId),
        _ => throw new ArgumentOutOfRangeException(nameof(change), change, null),
    };

    private sealed class CommitTrackingInterceptor : DbTransactionInterceptor
    {
        public int CommittedTransactions { get; private set; }
        public void Reset() => CommittedTransactions = 0;
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            CommittedTransactions++;
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    private sealed class FailNextSaveInterceptor : SaveChangesInterceptor
    {
        public bool FailNext { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("simulated database commit failure");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
