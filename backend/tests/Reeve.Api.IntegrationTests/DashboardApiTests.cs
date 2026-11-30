using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class DashboardApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public DashboardApiTests(ReeveApiFactory factory)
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

    [Fact]
    public async Task GetPersonalDashboards_Returns200_WithEmptyList()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("api/dashboards/personal");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<UserDashboardResponse>>();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task CreatePersonalDashboard_Returns200_WithCreatedDashboard()
    {
        await factory.SeedPowerUserAsync();
        var request = new CreateUserDashboardRequest("My Dashboard", "{}");

        var response = await client.PostAsJsonAsync("api/dashboards/personal", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<UserDashboardResponse>();
        result!.Name.Should().Be(request.Name);
        result.DefinitionJson.Should().Be(request.DefinitionJson);
    }

    [Fact]
    public async Task CreatePersonalDashboard_Returns403_WhenNoEditPermission()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.DashboardsEdit);
        var request = new CreateUserDashboardRequest("My Dashboard", "{}");

        var response = await client.PostAsJsonAsync("api/dashboards/personal", request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task UpdatePersonalDashboard_Returns200()
    {
        await factory.SeedPowerUserAsync();
        var createResponse = await client.PostAsJsonAsync("api/dashboards/personal", new CreateUserDashboardRequest("Initial", "{}"));
        var created = await createResponse.Content.ReadFromJsonAsync<UserDashboardResponse>();
        var updateRequest = new UpdateUserDashboardRequest("Updated", "{\"widgets\":[]}", 5);

        var response = await client.PutAsJsonAsync($"api/dashboards/personal/{created!.Id}", updateRequest);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<UserDashboardResponse>();
        result!.Name.Should().Be(updateRequest.Name);
        result.DefinitionJson.Should().Be(updateRequest.DefinitionJson);
        result.SortOrder.Should().Be(updateRequest.SortOrder);
    }

    [Fact]
    public async Task DeletePersonalDashboard_Returns204()
    {
        await factory.SeedPowerUserAsync();
        var createResponse = await client.PostAsJsonAsync("api/dashboards/personal", new CreateUserDashboardRequest("To Delete", "{}"));
        var created = await createResponse.Content.ReadFromJsonAsync<UserDashboardResponse>();

        var response = await client.DeleteAsync($"api/dashboards/personal/{created!.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var getResponse = await client.GetAsync("api/dashboards/personal");
        var list = await getResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<UserDashboardResponse>>();
        list.Should().NotContain(d => d.Id == created.Id);
    }

    [Fact]
    public async Task GetSharedDashboards_Returns200()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("api/dashboards/shared");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<SharedDashboardResponse>>();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateSharedDashboard_Returns403_WhenNotAdmin()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.DashboardsManage);
        var request = new CreateSharedDashboardRequest("Global", "{}");

        var response = await client.PostAsJsonAsync("api/dashboards/shared", request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GetTabConfig_Returns200()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("api/dashboards/tabs");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<UserTabEntryResponse>>();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task PinSharedDashboard_Returns200()
    {
        var adminId = await factory.CreateUserAsync("admin-user", SeedIds.AdministratorRoleId, true);
        TestAuthHandler.UserId = adminId;
        TestAuthHandler.UserName = "admin-user";
        var createSharedResponse = await client.PostAsJsonAsync("api/dashboards/shared", new CreateSharedDashboardRequest("Shared", "{}"));
        var shared = await createSharedResponse.Content.ReadFromJsonAsync<SharedDashboardResponse>();

        var memberId = await factory.CreateUserAsync("member-user", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = memberId;
        TestAuthHandler.UserName = "member-user";

        var response = await client.PostAsJsonAsync("api/dashboards/tabs/pin", new PinSharedDashboardRequest(shared!.Id));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var tabsResponse = await client.GetAsync("api/dashboards/tabs");
        var tabs = await tabsResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<UserTabEntryResponse>>();
        tabs.Should().ContainSingle(t => t.DashboardId == shared.Id && t.DashboardType == DashboardType.Shared);
    }

    [Fact]
    public async Task UnpinSharedDashboard_Returns204()
    {
        var adminId = await factory.CreateUserAsync("admin-unpin", SeedIds.AdministratorRoleId, true);
        TestAuthHandler.UserId = adminId;
        TestAuthHandler.UserName = "admin-unpin";
        var createSharedResponse = await client.PostAsJsonAsync("api/dashboards/shared", new CreateSharedDashboardRequest("Shared to Unpin", "{}"));
        var shared = await createSharedResponse.Content.ReadFromJsonAsync<SharedDashboardResponse>();

        var memberId = await factory.CreateUserAsync("member-unpin", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = memberId;
        TestAuthHandler.UserName = "member-unpin";
        await client.PostAsJsonAsync("api/dashboards/tabs/pin", new PinSharedDashboardRequest(shared!.Id));

        var response = await client.DeleteAsync($"api/dashboards/tabs/pin/{shared.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var tabsResponse = await client.GetAsync("api/dashboards/tabs");
        var tabs = await tabsResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<UserTabEntryResponse>>();
        tabs.Should().NotContain(t => t.DashboardId == shared.Id);
    }

    [Fact]
    public async Task UpdateSharedDashboard_Returns200_WhenAdmin()
    {
        var adminId = await factory.CreateUserAsync("admin-update-shared", SeedIds.AdministratorRoleId, true);
        TestAuthHandler.UserId = adminId;
        TestAuthHandler.UserName = "admin-update-shared";
        var createResponse = await client.PostAsJsonAsync("api/dashboards/shared", new CreateSharedDashboardRequest("Original Shared", "{}"));
        var shared = await createResponse.Content.ReadFromJsonAsync<SharedDashboardResponse>();
        var updateRequest = new UpdateSharedDashboardRequest("Updated Shared", "{\"w\":1}");

        var response = await client.PutAsJsonAsync($"api/dashboards/shared/{shared!.Id}", updateRequest);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<SharedDashboardResponse>();
        result!.Name.Should().Be(updateRequest.Name);
        result.DefinitionJson.Should().Be(updateRequest.DefinitionJson);
    }

    [Fact]
    public async Task DeleteSharedDashboard_Returns204_WhenAdmin()
    {
        var adminId = await factory.CreateUserAsync("admin-del-shared", SeedIds.AdministratorRoleId, true);
        TestAuthHandler.UserId = adminId;
        TestAuthHandler.UserName = "admin-del-shared";
        var createResponse = await client.PostAsJsonAsync("api/dashboards/shared", new CreateSharedDashboardRequest("To Delete Shared", "{}"));
        var shared = await createResponse.Content.ReadFromJsonAsync<SharedDashboardResponse>();

        var response = await client.DeleteAsync($"api/dashboards/shared/{shared!.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var listResponse = await client.GetAsync("api/dashboards/shared");
        var list = await listResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<SharedDashboardResponse>>();
        list.Should().NotContain(d => d.Id == shared.Id);
    }

    [Fact]
    public async Task SetDefaultSharedDashboard_Returns204_WhenAdmin()
    {
        var adminId = await factory.CreateUserAsync("admin-default-shared", SeedIds.AdministratorRoleId, true);
        TestAuthHandler.UserId = adminId;
        TestAuthHandler.UserName = "admin-default-shared";
        var createResponse = await client.PostAsJsonAsync("api/dashboards/shared", new CreateSharedDashboardRequest("Default Shared", "{}"));
        var shared = await createResponse.Content.ReadFromJsonAsync<SharedDashboardResponse>();

        var response = await client.PutAsync($"api/dashboards/shared/{shared!.Id}/default", null);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_power_user_manages_the_shared_dashboard_they_published()
    {
        await factory.SeedPowerUserAsync();
        var personal = await (await client.PostAsJsonAsync("api/dashboards/personal", new CreateUserDashboardRequest("Hall", "{}")))
            .Content.ReadFromJsonAsync<UserDashboardResponse>();
        var shared = await (await client.PostAsync($"api/dashboards/personal/{personal!.Id}/publish", null))
            .Content.ReadFromJsonAsync<SharedDashboardResponse>();

        var updated = await client.PutAsJsonAsync($"api/dashboards/shared/{shared!.Id}", new UpdateSharedDashboardRequest("Hall tablet", "{}"));
        var madeDefault = await client.PutAsync($"api/dashboards/shared/{shared.Id}/default", null);
        var deleted = await client.DeleteAsync($"api/dashboards/shared/{shared.Id}");

        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        madeDefault.StatusCode.Should().Be(HttpStatusCode.NoContent);
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Changing_a_shared_dashboard_is_refused_without_dashboards_manage()
    {
        await factory.SeedPowerUserAsync();
        var created = await (await client.PostAsJsonAsync("api/dashboards/shared", new CreateSharedDashboardRequest("Hall", "{}")))
            .Content.ReadFromJsonAsync<SharedDashboardResponse>();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.DashboardsManage);

        var updated = await client.PutAsJsonAsync($"api/dashboards/shared/{created!.Id}", new UpdateSharedDashboardRequest("Hall tablet", "{}"));
        var madeDefault = await client.PutAsync($"api/dashboards/shared/{created.Id}/default", null);
        var deleted = await client.DeleteAsync($"api/dashboards/shared/{created.Id}");

        new[] { updated.StatusCode, madeDefault.StatusCode, deleted.StatusCode }.Should().AllBeEquivalentTo(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task UpdateTabConfig_Returns204()
    {
        await factory.SeedPowerUserAsync();
        var request = new UpdateTabConfigRequest([]);

        var response = await client.PutAsJsonAsync("api/dashboards/tabs", request);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task UpdatePersonalDashboard_Returns404_WhenNotFound()
    {
        await factory.SeedPowerUserAsync();
        var unknownId = Guid.NewGuid();
        var updateRequest = new UpdateUserDashboardRequest("Updated", "{}", 1);

        var response = await client.PutAsJsonAsync($"api/dashboards/personal/{unknownId}", updateRequest);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeletePersonalDashboard_Returns404_WhenNotFound()
    {
        await factory.SeedPowerUserAsync();
        var unknownId = Guid.NewGuid();

        var response = await client.DeleteAsync($"api/dashboards/personal/{unknownId}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PublishPersonalDashboard_Returns200_WhenAdmin()
    {
        var adminId = await factory.CreateUserAsync("admin-publish", SeedIds.AdministratorRoleId, true);
        TestAuthHandler.UserId = adminId;
        TestAuthHandler.UserName = "admin-publish";

        var createResponse = await client.PostAsJsonAsync("api/dashboards/personal", new CreateUserDashboardRequest("To Publish", "{\"w\":1}"));
        var personal = await createResponse.Content.ReadFromJsonAsync<UserDashboardResponse>();

        var response = await client.PostAsync($"api/dashboards/personal/{personal!.Id}/publish", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<SharedDashboardResponse>();
        result!.Name.Should().Be(personal!.Name);

        var personalJson = System.Text.Json.JsonDocument.Parse(personal.DefinitionJson);
        var sharedJson = System.Text.Json.JsonDocument.Parse(result.DefinitionJson);
        System.Text.Json.JsonElement.DeepEquals(sharedJson.RootElement, personalJson.RootElement).Should().BeTrue();

        var sharedDashboardsResponse = await client.GetAsync("api/dashboards/shared");
        var sharedDashboards = await sharedDashboardsResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<SharedDashboardResponse>>();
        sharedDashboards.Should().Contain(d => d.Id == result.Id);
    }

    [Fact]
    public async Task PublishPersonalDashboard_Returns403_WhenNotAdmin()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.DashboardsManage);
        var createResponse = await client.PostAsJsonAsync("api/dashboards/personal", new CreateUserDashboardRequest("To Publish Fail", "{}"));
        var personal = await createResponse.Content.ReadFromJsonAsync<UserDashboardResponse>();

        var response = await client.PostAsync($"api/dashboards/personal/{personal!.Id}/publish", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
