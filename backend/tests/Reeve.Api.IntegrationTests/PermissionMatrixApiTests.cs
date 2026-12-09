using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PermissionMatrixApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public PermissionMatrixApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
        factory.Clock.Reset();
    }

    [Theory]
    [InlineData("admin",             "view dashboard",    true)]
    [InlineData("admin",             "control device",    true)]
    [InlineData("admin",             "edit workflow",     true)]
    [InlineData("admin",             "install blueprint", true)]
    [InlineData("admin",             "manage users",      true)]
    [InlineData("admin",             "view audit",        true)]
    [InlineData("admin",             "configure plugin",  true)]
    [InlineData("admin",             "send notification", true)]
    [InlineData("automation_editor", "view dashboard",    true)]
    [InlineData("automation_editor", "control device",    true)]
    [InlineData("automation_editor", "edit workflow",     true)]
    [InlineData("automation_editor", "install blueprint", true)]
    [InlineData("automation_editor", "manage users",      false)]
    [InlineData("automation_editor", "view audit",        false)]
    [InlineData("automation_editor", "configure plugin",  false)]
    [InlineData("automation_editor", "send notification", false)]
    [InlineData("viewer",            "view dashboard",    true)]
    [InlineData("viewer",            "control device",    false)]
    [InlineData("viewer",            "edit workflow",     false)]
    [InlineData("viewer",            "install blueprint", false)]
    [InlineData("viewer",            "manage users",      false)]
    [InlineData("viewer",            "view audit",        false)]
    [InlineData("viewer",            "configure plugin",  false)]
    [InlineData("viewer",            "send notification", false)]
    [InlineData("admin",             "view shared dashboards", true)]
    [InlineData("viewer",            "view shared dashboards", true)]
    [InlineData("guest",             "view shared dashboards", false)]
    [InlineData("viewer",            "pin shared dashboard",   true)]
    [InlineData("guest",             "pin shared dashboard",   false)]
    [InlineData("automation_editor", "preview expression",     true)]
    [InlineData("viewer",            "preview expression",     false)]
    [InlineData("guest",             "preview expression",     false)]
    [InlineData("guest",             "read helper schema",     false)]
    [InlineData("helper_editor",     "read helper schema",     true)]
    [InlineData("automation_editor", "read helper schema",     false)]
    public async Task PermissionMatrix(string role, string action, bool shouldAllow)
    {
        var rolePermissions = PermissionsForRole(role);
        var userId = await SeedRoleAndUserAsync(role, rolePermissions);
        TestAuthHandler.UserId = userId;
        TestAuthHandler.UserName = $"matrix-{role}";
        foreach (var permission in PermissionCodes.All)
        {
            if (!rolePermissions.Contains(permission))
            {
                TestAuthHandler.ExcludedPermissions.Add(permission);
            }
        }

        HttpResponseMessage response = action switch
        {
            "view dashboard"    => await client.GetAsync("/api/dashboards/personal"),
            "control device"    => await ExecuteControlDeviceAsync(),
            "edit workflow"     => await client.GetAsync("/api/workflows"),
            "install blueprint" => await client.GetAsync("/api/blueprints"),
            "manage users"      => await client.GetAsync("/api/admin/users"),
            "view audit"        => await client.GetAsync("/api/admin/audit"),
            "configure plugin"  => await client.GetAsync("/api/plugins/instances"),
            "send notification" => await ExecuteSendNotificationAsync(),
            "view shared dashboards" => await client.GetAsync("/api/dashboards/shared"),
            "pin shared dashboard" => await ExecutePinSharedDashboardAsync(),
            "preview expression" => await client.PostAsJsonAsync(
                "/api/expressions/preview", new { expression = "expr:1 + 1", contextScope = "global" }),
            "read helper schema" => await client.GetAsync("/api/expressions/context-schema?scope=helper"),
            _ => throw new InvalidOperationException($"Unknown action '{action}'."),
        };

        var body = await response.Content.ReadAsStringAsync();
        if (shouldAllow)
        {
            if (action == "control device")
            {
                response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
                    $"{role} should be allowed to {action} (status was {(int)response.StatusCode}, body: {body})");
            }
            else
            {
                ((int)response.StatusCode).Should().BeLessThan(400,
                    $"{role} should be allowed to {action} (status was {(int)response.StatusCode}, body: {body})");
            }
        }
        else
        {
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
                $"{role} should be denied {action} (status was {(int)response.StatusCode}, body: {body})");
        }
    }

    private async Task<HttpResponseMessage> ExecuteControlDeviceAsync()
    {
        var pluginInstanceId = await factory.CreatePluginInstanceAsync(
            "virtual-devices",
            $"Matrix Virtual {Guid.NewGuid():N}");

        var deviceId = await factory.CreateLogicalDeviceAsync(
            "Light",
            $"Matrix Light {Guid.NewGuid():N}",
            roomId: null,
            pluginInstanceId,
            externalId: $"matrix-{Guid.NewGuid():N}");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), deviceId, "light.isOn", "On", true, null));
            await db.SaveChangesAsync();
        }

        var request = new Reeve.Contracts.Devices.Canonical.CanonicalDeviceCommandRequest(
            Reeve.Contracts.Devices.Canonical.DeviceType.Light,
            new[]
            {
                Reeve.Contracts.Devices.Canonical.DeviceCommandValue.Toggle("light.isOn", true),
            });
        return await client.PostAsJsonAsync($"/api/devices/{deviceId}/canonical-commands", request);
    }

    private async Task<HttpResponseMessage> ExecutePinSharedDashboardAsync()
    {
        var sharedId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.SharedDashboards.Add(new SharedDashboard(sharedId, $"Matrix shared {sharedId:N}", "{}", false, factory.Clock.UtcNow));
            await db.SaveChangesAsync();
        }

        return await client.PostAsJsonAsync("/api/dashboards/tabs/pin", new PinSharedDashboardRequest(sharedId));
    }

    private async Task<HttpResponseMessage> ExecuteSendNotificationAsync()
    {
        var savedExclusions = TestAuthHandler.ExcludedPermissions.ToHashSet();
        var savedUserId = TestAuthHandler.UserId;
        TestAuthHandler.ExcludedPermissions.Clear();

        var adminUserId = await factory.CreateUserAsync(
            $"matrix-notif-admin-{Guid.NewGuid():N}",
            SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminUserId;

        var createResponse = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "notifications",
            $"Matrix Notifications {Guid.NewGuid():N}",
            true,
            new Dictionary<string, string>()));
        createResponse.EnsureSuccessStatusCode();
        var created = await createResponse.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        var instanceId = created!.Id;
        var plugins = factory.Services.GetRequiredService<IPluginInstanceManager>();
        await Waits.UntilAsync(() => plugins.GetOutputPlugin(instanceId) is not null, "the created instance is dispatchable as an output plugin");

        TestAuthHandler.UserId = savedUserId;
        TestAuthHandler.ExcludedPermissions.Clear();
        foreach (var excluded in savedExclusions)
        {
            TestAuthHandler.ExcludedPermissions.Add(excluded);
        }

        var request = new TestNotificationRequest("Permission Matrix", "Allowed check", "info");
        return await client.PostAsJsonAsync($"/api/integrations/{instanceId}/test-notification", request);
    }

    private static HashSet<string> PermissionsForRole(string role) => role switch
    {
        "admin" => [.. PermissionCodes.All],
        "automation_editor" =>
        [
            PermissionCodes.DashboardsView,
            PermissionCodes.DevicesView,
            PermissionCodes.DevicesControl,
            PermissionCodes.AutomationsManage,
            PermissionCodes.BlueprintsInstall,
            PermissionCodes.NotificationsSend,
        ],
        "viewer" =>
        [
            PermissionCodes.DashboardsView,
            PermissionCodes.DevicesView,
        ],
        "guest" =>
        [
            PermissionCodes.DevicesView,
            PermissionCodes.DevicesControl,
        ],
        "helper_editor" =>
        [
            PermissionCodes.DashboardsView,
            PermissionCodes.DevicesView,
            PermissionCodes.HelpersManage,
        ],
        _ => throw new InvalidOperationException($"Unknown role '{role}'."),
    };

    private async Task<Guid> SeedRoleAndUserAsync(string role, HashSet<string> permissions)
    {
        if (role == "admin")
        {
            return await factory.CreateUserAsync(
                $"matrix-admin-{Guid.NewGuid():N}",
                SeedIds.AdministratorRoleId,
                isBuiltInAdministrator: true);
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var roleId = Guid.NewGuid();
        var roleName = $"Matrix {role} {roleId:N}";
        db.Roles.Add(new Role(roleId, roleName, $"E2E-portable matrix role: {role}", isSystem: false));

        var permissionsByCode = await db.Permissions.AsNoTracking().ToDictionaryAsync(
            p => p.Code,
            p => p.Id,
            StringComparer.OrdinalIgnoreCase);

        foreach (var code in permissions)
        {
            if (!permissionsByCode.TryGetValue(code, out var permissionId))
            {
                throw new InvalidOperationException(
                    $"Seeded Permissions table is missing '{code}'. Did ReeveDatabaseInitializer drift from PermissionCodes?");
            }

            db.RolePermissions.Add(new RolePermission(roleId, permissionId));
        }

        var userId = Guid.NewGuid();
        var userName = $"matrix-{role}-{userId:N}";
        db.Users.Add(new User(userId, userName, userName, $"{userName}@example.com", UserStatus.Active, false));
        db.UserRoles.Add(new UserRole(userId, roleId, factory.Clock.UtcNow));

        await db.SaveChangesAsync();
        return userId;
    }
}
