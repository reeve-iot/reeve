using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class AdministrationApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public AdministrationApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        factory.Clock.Reset();
    }

    [Fact]
    public async Task PutOidcSettings_exposes_configured_provider_from_auth_endpoint()
    {
        var adminId = await factory.CreateUserAsync("admin-api", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var updateResponse = await client.PutAsJsonAsync(
            "/api/integrations/oidc",
            new UpdateOidcSettingsRequest(
                true,
                false,
                [
                    new OidcProviderConfigurationRequest(
                        Guid.NewGuid(),
                        "Authentik",
                        "https://auth.example.com/application/o/reeve/",
                        "https://auth.example.com/application/o/reeve/.well-known/openid-configuration",
                        "https://auth.example.com/application/o/authorize/",
                        "https://auth.example.com/application/o/token/",
                        "reeve-client",
                        "super-secret",
                        "openid profile email",
                        "/api/auth/oidc/callback",
                        true,
                        false,
                        null)
                ]));

        updateResponse.EnsureSuccessStatusCode();
        var providers = await client.GetFromJsonAsync<IReadOnlyCollection<OidcProviderSummaryResponse>>("/api/auth/oidc/providers");

        providers.Should().ContainSingle(provider => provider.Name == "Authentik");
    }

    [Fact]
    public async Task PutUserDeviceAccess_returns_hidden_override_details()
    {
        var adminId = await factory.CreateUserAsync("admin-access", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var memberId = await factory.CreateUserAsync("member-access", SeedIds.HouseholdMemberRoleId);
        var deviceId = await factory.CreateDeviceAsync("zigbee-access", "Hall Light", null, controllable: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PutAsJsonAsync($"/api/admin/users/{memberId}/device-access/{deviceId}", new UpdateUserDeviceAccessRequest("Hidden"));

        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<UserDeviceAccessResponse>();

        payload.Should().NotBeNull();
        payload!.OverrideMode.Should().Be("Hidden");
        payload.CanView.Should().BeFalse();
        payload.CanControl.Should().BeFalse();
        payload.ResolutionSource.Should().Be("HiddenOverride");
    }

    [Fact]
    public async Task DeleteUser_non_admin_user_returns_no_content()
    {
        var adminId = await factory.CreateUserAsync("admin-del-user", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var memberId = await factory.CreateUserAsync("member-del-user", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = adminId;

        var response = await client.DeleteAsync($"/api/admin/users/{memberId}");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task DeleteUser_last_admin_returns_conflict()
    {
        var adminId = await factory.CreateUserAsync("admin-del-last", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.DeleteAsync($"/api/admin/users/{adminId}");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task UpdateUser_disable_last_active_admin_returns_conflict()
    {
        var adminId = await factory.CreateUserAsync("last-admin-solo-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: false);
        TestAuthHandler.UserId = adminId;

        var request = new UpdateAdminUserRequest("last-admin-solo-admin", null, "Disabled", null);
        var response = await client.PutAsJsonAsync($"/api/admin/users/{adminId}", request);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("last_administrator");
    }

    [Fact]
    public async Task UpdateUser_disable_the_sole_built_in_admin_returns_built_in_administrator_conflict()
    {
        var adminId = await factory.CreateUserAsync("last-admin-solo-builtin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PutAsJsonAsync($"/api/admin/users/{adminId}", new UpdateAdminUserRequest("last-admin-solo-builtin", null, "Disabled", null));

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("built_in_administrator");
    }

    [Fact]
    public async Task UpdateUserRoles_demoting_the_built_in_admin_returns_built_in_administrator_conflict()
    {
        var adminId = await factory.CreateUserAsync("last-admin-builtin-roles", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        await factory.CreateUserAsync("last-admin-other-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: false);
        TestAuthHandler.UserId = adminId;

        var response = await client.PutAsJsonAsync($"/api/admin/users/{adminId}/roles", new UpdateUserRolesRequest([SeedIds.HouseholdMemberRoleId]));

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("built_in_administrator");
    }

    [Fact]
    public async Task UpdateUser_disable_admin_when_another_active_admin_exists_returns_success()
    {
        var actorId = await factory.CreateUserAsync("last-admin-admin-a", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var targetId = await factory.CreateUserAsync("last-admin-admin-b", SeedIds.AdministratorRoleId, isBuiltInAdministrator: false);
        TestAuthHandler.UserId = actorId;

        var request = new UpdateAdminUserRequest("last-admin-admin-b", null, "Disabled", null);
        var response = await client.PutAsJsonAsync($"/api/admin/users/{targetId}", request);

        response.EnsureSuccessStatusCode();
        var user = await response.Content.ReadFromJsonAsync<AdminUserResponse>();
        user!.Status.Should().Be("Disabled");
    }

    [Fact]
    public async Task UpdateUser_disable_non_admin_user_returns_success()
    {
        var adminId = await factory.CreateUserAsync("last-admin-admin-c", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var memberId = await factory.CreateUserAsync("last-admin-member-c", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = adminId;

        var request = new UpdateAdminUserRequest("last-admin-member-c", null, "Disabled", null);
        var response = await client.PutAsJsonAsync($"/api/admin/users/{memberId}", request);

        response.EnsureSuccessStatusCode();
        var user = await response.Content.ReadFromJsonAsync<AdminUserResponse>();
        user!.Status.Should().Be("Disabled");
    }

    [Fact]
    public async Task DeleteRole_non_system_role_returns_no_content()
    {
        var adminId = await factory.CreateUserAsync("admin-del-role", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var createResponse = await client.PostAsJsonAsync("/api/admin/roles", new CreateAdminRoleRequest("Custom Role", "A custom role", []));
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<AdminRoleResponse>();

        var response = await client.DeleteAsync($"/api/admin/roles/{created!.Id}");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task DeleteRole_system_role_returns_forbidden()
    {
        var adminId = await factory.CreateUserAsync("admin-del-sys-role", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.DeleteAsync($"/api/admin/roles/{SeedIds.AdministratorRoleId}");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task UpdateRole_system_role_returns_forbidden()
    {
        var adminId = await factory.CreateUserAsync("admin-upd-sys-role", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var updateRequest = new UpdateAdminRoleRequest("Renamed System Role", "should not be allowed", []);
        var response = await client.PutAsJsonAsync($"/api/admin/roles/{SeedIds.AdministratorRoleId}", updateRequest);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task PutDeviceAssignment_updates_room()
    {
        var adminId = await factory.CreateUserAsync("admin-devices", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var roomId = await factory.CreateRoomAsync("Kitchen");
        var deviceId = await factory.CreateDeviceAsync("zigbee-device", "Kitchen Switch", null, controllable: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PutAsJsonAsync($"/api/devices/{deviceId}/assignment", new UpdateDeviceAssignmentRequest(roomId));

        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadFromJsonAsync<DeviceAssignmentResponse>();

        payload.Should().NotBeNull();
        payload!.RoomId.Should().Be(roomId);
    }

    [Fact]
    public async Task GetUsers_returns_list_of_users()
    {
        var adminId = await factory.CreateUserAsync("admin-get-users", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/admin/users");

        response.EnsureSuccessStatusCode();
        var users = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<AdminUserResponse>>();
        users.Should().NotBeNull();
        users.Should().Contain(u => u.Id == adminId);
    }

    [Fact]
    public async Task CreateUser_returns_created_user()
    {
        var adminId = await factory.CreateUserAsync("admin-create-user", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var request = new CreateAdminUserRequest("newuser", "New User", "newuser@example.com", "Active", "Password123!", [SeedIds.HouseholdMemberRoleId]);
        var response = await client.PostAsJsonAsync("/api/admin/users", request);

        response.EnsureSuccessStatusCode();
        var user = await response.Content.ReadFromJsonAsync<AdminUserResponse>();
        user.Should().NotBeNull();
        user!.UserName.Should().Be("newuser");
        user.DisplayName.Should().Be("New User");
    }

    [Fact]
    public async Task UpdateUser_returns_updated_user()
    {
        var adminId = await factory.CreateUserAsync("admin-upd-user", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var memberId = await factory.CreateUserAsync("member-upd-user", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = adminId;

        var request = new UpdateAdminUserRequest("Updated Name", "updated@example.com", "Active", null);
        var response = await client.PutAsJsonAsync($"/api/admin/users/{memberId}", request);

        response.EnsureSuccessStatusCode();
        var user = await response.Content.ReadFromJsonAsync<AdminUserResponse>();
        user.Should().NotBeNull();
        user!.DisplayName.Should().Be("Updated Name");
    }

    [Fact]
    public async Task GetRoles_returns_all_roles()
    {
        var adminId = await factory.CreateUserAsync("admin-get-roles", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/admin/roles");

        response.EnsureSuccessStatusCode();
        var roles = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<AdminRoleResponse>>();
        roles.Should().NotBeNull();
        roles.Should().NotBeEmpty();
    }

    [Fact]
    public async Task CreateRole_returns_created_role()
    {
        var adminId = await factory.CreateUserAsync("admin-create-role", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var request = new CreateAdminRoleRequest("Test Role", "A test role", []);
        var response = await client.PostAsJsonAsync("/api/admin/roles", request);

        response.EnsureSuccessStatusCode();
        var role = await response.Content.ReadFromJsonAsync<AdminRoleResponse>();
        role.Should().NotBeNull();
        role!.Name.Should().Be("Test Role");
        role.Description.Should().Be("A test role");
    }

    [Fact]
    public async Task UpdateRole_returns_updated_role()
    {
        var adminId = await factory.CreateUserAsync("admin-upd-role", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var createResponse = await client.PostAsJsonAsync("/api/admin/roles", new CreateAdminRoleRequest("Update Me", "Before update", []));
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<AdminRoleResponse>();

        var updateRequest = new UpdateAdminRoleRequest("Updated Role", "After update", []);
        var response = await client.PutAsJsonAsync($"/api/admin/roles/{created!.Id}", updateRequest);

        response.EnsureSuccessStatusCode();
        var role = await response.Content.ReadFromJsonAsync<AdminRoleResponse>();
        role.Should().NotBeNull();
        role!.Name.Should().Be("Updated Role");
    }

    [Fact]
    public async Task GetPermissions_returns_all_permissions()
    {
        var adminId = await factory.CreateUserAsync("admin-get-perms", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/admin/permissions");

        response.EnsureSuccessStatusCode();
        var permissions = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<PermissionResponse>>();
        permissions.Should().NotBeNull();
        permissions.Should().NotBeEmpty();
    }

    [Fact]
    public async Task GetAuditEntries_returns_audit_log()
    {
        var adminId = await factory.CreateUserAsync("admin-get-audit", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/admin/audit");

        response.EnsureSuccessStatusCode();
        var auditResponse = await response.Content.ReadFromJsonAsync<PaginatedAuditEntriesResponse>();
        auditResponse.Should().NotBeNull();
        auditResponse!.Entries.Should().NotBeNull();
    }

    [Fact]
    public async Task ExportAuditCsv_streams_a_complete_body()
    {
        var adminId = await factory.CreateUserAsync("admin-audit-csv", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.AuditEntries.Add(new AuditEntry(
                Guid.NewGuid(), adminId, "r10.audit.csv.oldest", "test", "oldest row", "{}",
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
            db.AuditEntries.Add(new AuditEntry(
                Guid.NewGuid(), adminId, "r10.audit.csv.newest", "test", "newest row", "{}",
                new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero)));
            await db.SaveChangesAsync();
        }

        var response = await client.GetAsync("/api/admin/audit/export.csv");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/csv");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().StartWith("Id,UserId,EventType,Scope,Description,Metadata,CreatedAtUtc");
        body.Should().Contain("r10.audit.csv.newest");
        body.Should().Contain("r10.audit.csv.oldest", "a body cut short by the aborted flush loses the tail");
    }

    [Fact]
    public async Task ExportAuditCsv_with_the_audit_log_switched_off_is_refused_without_a_download()
    {
        var adminId = await factory.CreateUserAsync("admin-audit-off", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
        var capabilities = Substitute.For<IDeploymentCapabilities>();
        capabilities.IsOn(Arg.Any<CapabilitySwitch>()).Returns(call => call.Arg<CapabilitySwitch>() != CapabilitySwitches.AuditLog);
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDeploymentCapabilities>();
            services.AddSingleton(capabilities);
        }));

        var response = await host.CreateClient().GetAsync("/api/admin/audit/export.csv");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        response.Content.Headers.ContentDisposition.Should().BeNull();
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("errorCode").GetString().Should().Be("capability_switched_off");
    }

    [Fact]
    public async Task UpdateUserRoles_assigns_role_to_user()
    {
        var adminId = await factory.CreateUserAsync("admin-upd-roles", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var memberId = await factory.CreateUserAsync("member-upd-roles", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = adminId;

        var request = new UpdateUserRolesRequest([SeedIds.AdministratorRoleId]);
        var response = await client.PutAsJsonAsync($"/api/admin/users/{memberId}/roles", request);

        response.EnsureSuccessStatusCode();
        var user = await response.Content.ReadFromJsonAsync<AdminUserResponse>();
        user.Should().NotBeNull();
        user!.RoleIds.Should().Contain(SeedIds.AdministratorRoleId);
    }

    [Fact]
    public async Task GetUserDeviceAccess_returns_device_list()
    {
        var adminId = await factory.CreateUserAsync("admin-get-dev-acc", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var memberId = await factory.CreateUserAsync("member-get-dev-acc", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync($"/api/admin/users/{memberId}/device-access");

        response.EnsureSuccessStatusCode();
        var access = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<UserDeviceAccessResponse>>();
        access.Should().NotBeNull();
    }

    [Fact]
    public async Task DeleteUser_who_owns_a_scene_returns_409_conflict_not_500()
    {
        var adminId = await factory.CreateUserAsync("admin-rs04", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var memberId = await factory.CreateUserAsync("member-rs04", SeedIds.HouseholdMemberRoleId);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.Scenes.Add(new Scene(
                Guid.NewGuid(),
                "Test Scene",
                null,
                null,
                null,
                true,
                memberId,
                DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        TestAuthHandler.UserId = adminId;

        var response = await client.DeleteAsync($"/api/admin/users/{memberId}");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict,
            "deleting a user who owns scenes must yield 409 Conflict, not 500");

        var problem = await response.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Detail!.ToLowerInvariant().Should().Contain("scene");
    }

    [Fact]
    public async Task DeleteUser_who_owns_no_scenes_returns_no_content()
    {
        var adminId = await factory.CreateUserAsync("admin-rs04-ok", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var memberId = await factory.CreateUserAsync("member-rs04-ok", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = adminId;

        var response = await client.DeleteAsync($"/api/admin/users/{memberId}");

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.NoContent);
    }
}
