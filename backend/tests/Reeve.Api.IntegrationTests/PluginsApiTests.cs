using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginsApiTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public PluginsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task GetPluginTypes_returns_registered_plugin_types()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-types", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/plugins/types");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var types = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<PluginTypeResponse>>();
        types.Should().NotBeNull();
        types!.Should().Contain(t => t.PluginTypeId == "zigbee2mqtt");
    }

    [Fact]
    public async Task GetPluginTypes_returns_403_for_member_without_integrations_manage_permission()
    {
        var memberId = await factory.CreateUserAsync("plugins-member-types", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = memberId;

        var response = await client.GetAsync("/api/plugins/types");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GetInstances_hides_the_platform_owned_system_instance_when_no_custom_instances_exist()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-instances-empty", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/plugins/instances");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var instances = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<PluginInstanceResponse>>();
        instances.Should().NotBeNull();
        instances!.Should().NotContain(i => i.PluginTypeId == "virtual-devices");
        instances!.Should().NotContain(i => i.PluginTypeId == SeedIds.SystemPluginTypeId);
    }

    [Theory]
    [InlineData("GET", "/api/plugins/instances/{0}")]
    [InlineData("DELETE", "/api/plugins/instances/{0}")]
    [InlineData("GET", "/api/plugins/instances/{0}/diagnostics")]
    [InlineData("GET", "/api/plugins/instances/{0}/diagnostics-view")]
    [InlineData("GET", "/api/plugins/instances/{0}/reload-preview")]
    [InlineData("POST", "/api/plugins/instances/{0}/resync")]
    [InlineData("POST", "/api/plugins/instances/{0}/reload")]
    [InlineData("POST", "/api/plugins/{0}/options-flow/start")]
    public async Task Instance_endpoints_return_404_for_the_platform_owned_system_instance(string method, string pathTemplate)
    {
        var userName = "plugins-admin-system-" + method.ToLowerInvariant()
            + pathTemplate.Replace("/api/plugins", string.Empty).Replace("{0}", string.Empty).Replace("/", "-");
        var adminId = await factory.CreateUserAsync(userName, SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var path = string.Format(CultureInfo.InvariantCulture, pathTemplate, SeedIds.SystemPluginInstanceId);
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetInstances_returns_seeded_plugin_instance()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-instances-list", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        await factory.CreatePluginInstanceAsync("zigbee2mqtt", "My Zigbee Bridge");

        var response = await client.GetAsync("/api/plugins/instances");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var instances = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<PluginInstanceResponse>>();
        instances.Should().NotBeNull();
        instances!.Should().Contain(i => i.DisplayName == "My Zigbee Bridge" && i.PluginTypeId == "zigbee2mqtt");
    }

    [Fact]
    public async Task GetInstance_returns_404_for_nonexistent_id()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-get-404", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync($"/api/plugins/instances/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetInstance_returns_seeded_plugin_instance_by_id()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-get-ok", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "Example Plugin Integration");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var instance = await response.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        instance.Should().NotBeNull();
        instance!.Id.Should().Be(instanceId);
        instance.DisplayName.Should().Be("Example Plugin Integration");
        instance.PluginTypeId.Should().Be("unregistered-plugin");
        instance.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task CreateInstance_returns_404_for_unknown_plugin_type()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-create-404", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "nonexistent-plugin-type",
            "Test Instance",
            true,
            new Dictionary<string, string>()));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task UpdateInstance_returns_404_for_nonexistent_id()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-update-404", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PutAsJsonAsync($"/api/plugins/instances/{Guid.NewGuid()}", new UpdatePluginInstanceRequest(
            "Updated Name",
            true,
            new Dictionary<string, string>()));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task UpdateInstance_updates_display_name_for_existing_instance()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-update-ok", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Original Name");

        var response = await client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}", new UpdatePluginInstanceRequest(
            "Updated Bridge Name",
            true,
            new Dictionary<string, string>
            {
                ["Host"] = "mqtt.local",
                ["Port"] = "1883",
                ["TopicPrefix"] = "zigbee2mqtt",
                ["ClientId"] = "reeve-z2m-update-test",
            }));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        result.Should().NotBeNull();
        result!.DisplayName.Should().Be("Updated Bridge Name");
    }

    [Fact]
    public async Task UpdateInstance_changing_enabled_and_display_name_together_is_acknowledged_with_one_change_entry()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-update-both", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Original Name");
        var before = await ScalarAsync("SELECT coalesce(max(seq), 0) FROM reeve_cluster.change_log", null);

        var response = await client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}", new UpdatePluginInstanceRequest(
            "Renamed And Disabled",
            false,
            new Dictionary<string, string>
            {
                ["Host"] = "mqtt.local",
                ["Port"] = "1883",
                ["TopicPrefix"] = "zigbee2mqtt",
                ["ClientId"] = "reeve-z2m-both-test",
            }));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        result!.DisplayName.Should().Be("Renamed And Disabled");
        result.IsEnabled.Should().BeFalse();
        var entries = await ScalarAsync(
            "SELECT count(*) FROM reeve_cluster.change_log WHERE seq > @seq AND aggregate_type = 'plugin_instance' AND aggregate_key = @key",
            instanceId.ToString(), before);
        entries.Should().Be(1);
    }

    private async Task<long> ScalarAsync(string sql, string? key, long after = 0)
    {
        await using var connection = new NpgsqlConnection(factory.PostgresConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("seq", after);
        if (key is not null)
            command.Parameters.AddWithValue("key", key);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task DeleteInstance_returns_404_for_nonexistent_id()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-delete-404", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.DeleteAsync($"/api/plugins/instances/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteInstance_removes_instance_and_associated_logical_devices()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-delete-orphan", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Bridge To Delete");
        var deviceId = await factory.CreateDeviceWithPluginInstanceAsync("0xdel001", "Sensor To Orphan", instanceId);

        var deleteResponse = await client.DeleteAsync($"/api/plugins/instances/{instanceId}");

        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var instanceStillExists = await dbContext.PluginInstances.AnyAsync(pi => pi.Id == instanceId);
        instanceStillExists.Should().BeFalse();

        var device = await dbContext.LogicalDevices.FirstOrDefaultAsync(d => d.Id == deviceId);
        device.Should().BeNull();
    }

    [Fact]
    public async Task SetEnabled_returns_404_for_nonexistent_id()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-enable-404", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PutAsJsonAsync($"/api/plugins/instances/{Guid.NewGuid()}/enabled", new SetPluginInstanceEnabledRequest(false));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SetEnabled_disables_an_enabled_instance()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-disable-ok", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Bridge To Disable", isEnabled: true);

        var response = await client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}/enabled", new SetPluginInstanceEnabledRequest(false));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        result.Should().NotBeNull();
        result!.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task TriggerResync_returns_404_for_nonexistent_id()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-resync-404", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PostAsync($"/api/plugins/instances/{Guid.NewGuid()}/resync", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task TriggerResync_returns_400_for_instance_without_running_input_plugin()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-resync-400", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Stopped Bridge", isEnabled: false);

        var response = await client.PostAsync($"/api/plugins/instances/{instanceId}/resync", null);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetPluginTypes_returns_403_for_member_user()
    {
        var memberId = await factory.CreateUserAsync("plugins-member-types-forbidden", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = memberId;

        var typesResponse = await client.GetAsync("/api/plugins/types");
        typesResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var instancesResponse = await client.GetAsync("/api/plugins/instances");
        instancesResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task CreateInstance_returns_201_for_valid_plugin_type()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-create-ok", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "notifications",
            "My Notifications Plugin",
            true,
            new Dictionary<string, string>()));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var result = await response.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        result.Should().NotBeNull();
        result!.PluginTypeId.Should().Be("notifications");
        result.DisplayName.Should().Be("My Notifications Plugin");
        result.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task ReloadInstance_returns_200_and_reload_response()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-reload-ok", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Reload Test", isEnabled: false);

        var enableResponse = await client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}/enabled",
            new SetPluginInstanceEnabledRequest(true));
        enableResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        await factory.RunPluginInstanceAsync(instanceId);

        var response = await client.PostAsync($"/api/plugins/instances/{instanceId}/reload", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var reloadResponse = await response.Content.ReadFromJsonAsync<PluginReloadResponse>();
        reloadResponse.Should().NotBeNull();
        reloadResponse!.InstanceId.Should().Be(instanceId);
        reloadResponse.PluginTypeId.Should().Be("zigbee2mqtt");
        reloadResponse.ReplicaId.Should().NotBeNullOrEmpty();
        reloadResponse.Message.Should().Be("The plugin instance was reloaded.");
    }

    [Fact]
    public async Task ReloadInstance_returns_404_for_nonexistent_instance()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-reload-404", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PostAsync($"/api/plugins/instances/{Guid.NewGuid()}/reload", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ReloadInstance_returns_403_for_member_without_integrations_manage_permission()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-reload-setup", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "Example Plugin Reload Permission Test");

        var memberId = await factory.CreateUserAsync("plugins-member-reload-403", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = memberId;

        var response = await client.PostAsync($"/api/plugins/instances/{instanceId}/reload", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ReloadInstance_returns_409_when_plugin_is_not_running()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-reload-409", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("unregistered-plugin", "Example Plugin Not Running", isEnabled: false);

        var response = await client.PostAsync($"/api/plugins/instances/{instanceId}/reload", null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Detail.Should().Contain("not running");
    }

    [Fact]
    public async Task ReloadInstance_multiple_times_succeeds()
    {
        var adminId = await factory.CreateUserAsync("plugins-admin-reload-multiple", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Multi-Reload Test", isEnabled: false);

        var enableResponse = await client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}/enabled",
            new SetPluginInstanceEnabledRequest(true));
        enableResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        await factory.RunPluginInstanceAsync(instanceId);

        var firstReloadResponse = await client.PostAsync($"/api/plugins/instances/{instanceId}/reload", null);
        firstReloadResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var firstReload = await firstReloadResponse.Content.ReadFromJsonAsync<PluginReloadResponse>();
        firstReload.Should().NotBeNull();
        firstReload!.InstanceId.Should().Be(instanceId);

        var secondReloadResponse = await client.PostAsync($"/api/plugins/instances/{instanceId}/reload", null);
        secondReloadResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var secondReload = await secondReloadResponse.Content.ReadFromJsonAsync<PluginReloadResponse>();
        secondReload.Should().NotBeNull();
        secondReload!.InstanceId.Should().Be(instanceId);

        var thirdReloadResponse = await client.PostAsync($"/api/plugins/instances/{instanceId}/reload", null);
        thirdReloadResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var thirdReload = await thirdReloadResponse.Content.ReadFromJsonAsync<PluginReloadResponse>();
        thirdReload.Should().NotBeNull();
        thirdReload!.InstanceId.Should().Be(instanceId);
    }
}
