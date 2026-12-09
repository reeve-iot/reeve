using Reeve.Api.IntegrationTests.ClusterAcceptance;
using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class IntegrationsApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public IntegrationsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
    }

    [Fact]
    public async Task GetIntegrations_returns_integrations_response()
    {
        var adminId = await factory.CreateUserAsync("integrations-admin-get", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/integrations");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IntegrationsResponse>();
        result.Should().NotBeNull();
        result!.Statuses.Should().NotBeNull();
        result.Oidc.Should().NotBeNull();
    }

    [Fact]
    public async Task GetIntegrations_returns_oidc_status_when_no_plugin_instances_exist()
    {
        var adminId = await factory.CreateUserAsync("integrations-admin-empty", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/integrations");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IntegrationsResponse>();
        result.Should().NotBeNull();
        result!.Statuses.Should().NotBeNull();
    }

    [Fact]
    public async Task GetIntegrationHealth_returns_health_response()
    {
        var adminId = await factory.CreateUserAsync("integrations-admin-health", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.GetAsync("/api/integrations/health");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IntegrationHealthResponse>();
        result.Should().NotBeNull();
        result!.Statuses.Should().NotBeNull();
    }

    [Fact]
    public async Task GetIntegrationHealth_includes_plugin_instance_status()
    {
        var adminId = await factory.CreateUserAsync("integrations-admin-health-with-instance", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        await factory.CreatePluginInstanceAsync("zigbee2mqtt", "My Zigbee Bridge");

        var response = await client.GetAsync("/api/integrations/health");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IntegrationHealthResponse>();
        result.Should().NotBeNull();
        result!.Statuses.Should().NotBeEmpty();
    }

    [Fact]
    public async Task GetIntegrations_returns_403_for_household_member()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/integrations");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GetIntegrationHealth_returns_403_for_household_member()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/integrations/health");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task TestNotification_returns_200_with_results()
    {
        var adminId = await factory.CreateUserAsync("integrations-admin-test-notif", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var createResponse = await client.PostAsJsonAsync("/api/plugins/instances", new CreatePluginInstanceRequest(
            "notifications",
            "My Notifications",
            true,
            new Dictionary<string, string>()));

        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResponse.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        var instanceId = created!.Id;
        var plugins = factory.Services.GetRequiredService<IPluginInstanceManager>();
        await Waits.UntilAsync(() => plugins.GetOutputPlugin(instanceId) is not null, "the created instance is dispatchable as an output plugin");

        var request = new TestNotificationRequest("Test Title", "Test Message", "info");
        var response = await client.PostAsJsonAsync($"/api/integrations/{instanceId}/test-notification", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<TestNotificationResponse>();
        result.Should().NotBeNull();
        result!.Results.Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateOidcSettings_returns_403_for_non_admin()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PutAsJsonAsync("/api/integrations/oidc", new UpdateOidcSettingsRequest(false, false, []));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task UpdateOidcSettings_returns_ok_for_admin_with_disabled_oidc()
    {
        var adminId = await factory.CreateUserAsync("integrations-admin-oidc-disable", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await client.PutAsJsonAsync("/api/integrations/oidc", new UpdateOidcSettingsRequest(false, false, []));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<OidcSettingsResponse>();
        result.Should().NotBeNull();
        result!.Enabled.Should().BeFalse();
        result.Providers.Should().BeEmpty();
    }
}
