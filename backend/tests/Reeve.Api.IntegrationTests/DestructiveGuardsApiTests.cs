using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class DestructiveGuardsApiTests : IDisposable
{
    private const string ArrangePassword = "SecurePass123!";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public DestructiveGuardsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
    }

    [Fact(DisplayName = "DestructiveGuards: self-delete returns 409 cannot_delete_self")]
    public async Task SelfDelete_returns_409_cannot_delete_self()
    {
        var adminId = await factory.CreateUserAsync("destructive-self-del", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        await factory.CreateUserAsync("destructive-self-del-other", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.DeleteAsync($"/api/admin/users/{adminId}");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Extensions.Should().ContainKey("errorCode");
        problem.Extensions["errorCode"]!.ToString().Should().Be("cannot_delete_self");
    }

    [Fact(DisplayName = "DestructiveGuards: self-delete user still exists after blocked attempt")]
    public async Task SelfDelete_user_still_exists_after_blocked_attempt()
    {
        var adminId = await factory.CreateUserAsync("destructive-self-persist", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        await factory.CreateUserAsync("destructive-self-persist-other", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        await client.DeleteAsync($"/api/admin/users/{adminId}");

        var getResponse = await client.GetAsync("/api/admin/users");
        getResponse.EnsureSuccessStatusCode();
        var users = await getResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<AdminUserResponse>>();
        users.Should().Contain(u => u.Id == adminId);
    }

    [Fact(DisplayName = "DestructiveGuards: a non-admin users.manage holder cannot delete the last admin (403)")]
    public async Task DeleteLastAdmin_asNonAdminUserManager_returns_403()
    {
        var onlyAdminId = await factory.CreateUserAsync("destructive-only-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        var managerId = await CreateUserWithUsersManagePermissionAsync("destructive-mgr-del");
        TestAuthHandler.UserId = managerId;

        var response = await client.DeleteAsync($"/api/admin/users/{onlyAdminId}");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "a non-system-admin may never administer a system administrator");

        TestAuthHandler.UserId = onlyAdminId;
        var users = await client.GetFromJsonAsync<IReadOnlyCollection<AdminUserResponse>>("/api/admin/users");
        users.Should().Contain(u => u.Id == onlyAdminId, "the deletion must not have taken effect");
    }

    [Fact(DisplayName = "DestructiveGuards: demoting last admin returns 409 last_administrator")]
    public async Task DemoteLastAdmin_returns_409_last_administrator()
    {
        var onlyAdminId = await factory.CreateUserAsync("destructive-demote-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: false);
        TestAuthHandler.UserId = onlyAdminId;

        var response = await client.PutAsJsonAsync(
            $"/api/admin/users/{onlyAdminId}/roles",
            new UpdateUserRolesRequest([SeedIds.HouseholdMemberRoleId]));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Extensions.Should().ContainKey("errorCode");
        problem.Extensions["errorCode"]!.ToString().Should().Be("last_administrator");
    }

    [Fact(DisplayName = "a non-admin roles.manage holder gets 403 re-roling an administrator")]
    public async Task DemoteAdmin_asNonAdminRolesManager_returns_403()
    {
        var onlyAdminId = await factory.CreateUserAsync("r6c1-demote-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        var managerId = await CreateUserWithRolesManagePermissionAsync("r6c1-mgr-demote");
        TestAuthHandler.UserId = managerId;

        var response = await client.PutAsJsonAsync(
            $"/api/admin/users/{onlyAdminId}/roles",
            new UpdateUserRolesRequest([SeedIds.HouseholdMemberRoleId]));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "a non-system-admin may never administer a system administrator");
    }

    [Fact(DisplayName = "DestructiveGuards: deleting role assigned to user returns 409 role_in_use")]
    public async Task DeleteAssignedRole_returns_409_role_in_use()
    {
        var adminId = await factory.CreateUserAsync("destructive-role-in-use-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var createRoleResponse = await client.PostAsJsonAsync("/api/admin/roles", new CreateAdminRoleRequest("Guard InUse Role", "Role for Guard test", []));
        createRoleResponse.EnsureSuccessStatusCode();
        var createdRole = await createRoleResponse.Content.ReadFromJsonAsync<AdminRoleResponse>();

        var createUserResponse = await client.PostAsJsonAsync("/api/admin/users", new CreateAdminUserRequest(
            "destructive-role-inuse-user", "Guard User", null, "Active", ArrangePassword, [createdRole!.Id]));
        createUserResponse.EnsureSuccessStatusCode();

        var response = await client.DeleteAsync($"/api/admin/roles/{createdRole.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Extensions.Should().ContainKey("errorCode");
        problem.Extensions["errorCode"]!.ToString().Should().Be("role_in_use");
    }

    [Fact(DisplayName = "DestructiveGuards: role still exists after blocked role_in_use attempt")]
    public async Task DeleteAssignedRole_role_still_exists_after_blocked_attempt()
    {
        var adminId = await factory.CreateUserAsync("destructive-role-exist-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var createRoleResponse = await client.PostAsJsonAsync("/api/admin/roles", new CreateAdminRoleRequest("Guard Persist Role", "Should persist", []));
        createRoleResponse.EnsureSuccessStatusCode();
        var createdRole = await createRoleResponse.Content.ReadFromJsonAsync<AdminRoleResponse>();

        var createUserResponse = await client.PostAsJsonAsync("/api/admin/users", new CreateAdminUserRequest(
            "destructive-role-persist-user", "Guard Persist User", null, "Active", ArrangePassword, [createdRole!.Id]));
        createUserResponse.EnsureSuccessStatusCode();

        await client.DeleteAsync($"/api/admin/roles/{createdRole.Id}");

        var rolesResponse = await client.GetAsync("/api/admin/roles");
        rolesResponse.EnsureSuccessStatusCode();
        var roles = await rolesResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<AdminRoleResponse>>();
        roles.Should().Contain(r => r.Id == createdRole.Id);
    }

    [Fact(DisplayName = "DestructiveGuards: restart without confirm returns 400")]
    public async Task RestartWithoutConfirm_returns_400()
    {
        var adminId = await factory.CreateUserAsync("destructive-restart-no-confirm", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PostAsync("/api/system/replicas/any/restart",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(Reeve.Contracts.SystemReplicaErrorCodes.RestartConfirmRequired);
    }

    [Fact(DisplayName = "DestructiveGuards: restart with confirm false returns 400")]
    public async Task RestartWithConfirmFalse_returns_400()
    {
        var adminId = await factory.CreateUserAsync("destructive-restart-false", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PostAsJsonAsync("/api/system/replicas/any/restart", new { confirm = false });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(Reeve.Contracts.SystemReplicaErrorCodes.RestartConfirmRequired);
    }

    [Fact(DisplayName = "DestructiveGuards: restart with confirm true returns 202")]
    public async Task RestartWithConfirmTrue_returns_202()
    {
        var adminId = await factory.CreateUserAsync("destructive-restart-confirm", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        using var isolatedFactory = factory.WithWebHostBuilder(_ => { });
        var isolatedClient = isolatedFactory.CreateClient();

        var selfId = isolatedFactory.Services.GetRequiredService<IBackendReplicas>().Self.ReplicaId;
        var response = await isolatedClient.PostAsJsonAsync($"/api/system/replicas/{Uri.EscapeDataString(selfId)}/restart", new { confirm = true });

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    private async Task<Guid> CreateUserWithUsersManagePermissionAsync(string userName)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();

        var roleId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        db.Roles.Add(new Role(roleId, $"Guard Manager ({userName})", "Test manager role", false));
        db.RolePermissions.Add(new RolePermission(roleId, SeedIds.PermissionUsersManageId));
        db.Users.Add(new User(userId, userName, userName, $"{userName}@example.com", UserStatus.Active, false));
        db.UserRoles.Add(new UserRole(userId, roleId, clock.UtcNow));
        await db.SaveChangesAsync();

        return userId;
    }

    private async Task<Guid> CreateUserWithRolesManagePermissionAsync(string userName)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();

        var roleId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        db.Roles.Add(new Role(roleId, $"Guard Role Manager ({userName})", "Test role manager", false));
        db.RolePermissions.Add(new RolePermission(roleId, SeedIds.PermissionRolesManageId));
        db.Users.Add(new User(userId, userName, userName, $"{userName}@example.com", UserStatus.Active, false));
        db.UserRoles.Add(new UserRole(userId, roleId, clock.UtcNow));
        await db.SaveChangesAsync();

        return userId;
    }

    [Fact(DisplayName = "DestructiveGuards: deleting non-last admin returns 204")]
    public async Task DeleteNonLastAdmin_returns_204()
    {
        var adminId = await factory.CreateUserAsync("destructive-pos-admin1", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var adminId2 = await factory.CreateUserAsync("destructive-pos-admin2", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.DeleteAsync($"/api/admin/users/{adminId2}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact(DisplayName = "DestructiveGuards: deleting unassigned role returns 204")]
    public async Task DeleteUnassignedRole_returns_204()
    {
        var adminId = await factory.CreateUserAsync("destructive-pos-role-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var createRoleResponse = await client.PostAsJsonAsync("/api/admin/roles", new CreateAdminRoleRequest("Guard Unused Role", "No users", []));
        createRoleResponse.EnsureSuccessStatusCode();
        var createdRole = await createRoleResponse.Content.ReadFromJsonAsync<AdminRoleResponse>();

        var response = await client.DeleteAsync($"/api/admin/roles/{createdRole!.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact(DisplayName = "a non-admin users.manage holder cannot delete the last ACTIVE admin (403)")]
    public async Task DeleteLastActiveAdmin_withDisabledOtherAdmin_returns_403()
    {
        var activeAdminId = await factory.CreateUserAsync("last-admin-active-admin-del", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        await CreateDisabledAdminAsync("last-admin-disabled-admin-del");

        var managerId = await CreateUserWithUsersManagePermissionAsync("last-admin-mgr-del");
        TestAuthHandler.UserId = managerId;

        var response = await client.DeleteAsync($"/api/admin/users/{activeAdminId}");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "a non-system-admin may never administer a system administrator");

        TestAuthHandler.UserId = activeAdminId;
        var users = await client.GetFromJsonAsync<IReadOnlyCollection<AdminUserResponse>>("/api/admin/users");
        users.Should().Contain(u => u.Id == activeAdminId, "the deletion must not have taken effect");
    }

    [Fact(DisplayName = "demoting last ACTIVE admin (disabled admin remains) returns 409 last_administrator")]
    public async Task DemoteLastActiveAdmin_withDisabledOtherAdmin_returns_409()
    {
        var activeAdminId = await factory.CreateUserAsync("last-admin-active-admin-dem", SeedIds.AdministratorRoleId, isBuiltInAdministrator: false);
        await CreateDisabledAdminAsync("last-admin-disabled-admin-dem");

        TestAuthHandler.UserId = activeAdminId;

        var response = await client.PutAsJsonAsync(
            $"/api/admin/users/{activeAdminId}/roles",
            new UpdateUserRolesRequest([SeedIds.HouseholdMemberRoleId]));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Extensions["errorCode"]!.ToString().Should().Be("last_administrator");
    }

    private async Task CreateDisabledAdminAsync(string userName)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();

        var userId = Guid.NewGuid();
        db.Users.Add(new User(userId, userName, userName, $"{userName}@example.com", UserStatus.Disabled, false));
        db.UserRoles.Add(new UserRole(userId, SeedIds.AdministratorRoleId, clock.UtcNow));
        await db.SaveChangesAsync();
    }
}
