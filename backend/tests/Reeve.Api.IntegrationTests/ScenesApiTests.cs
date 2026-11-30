using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ScenesApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public ScenesApiTests(ReeveApiFactory factory)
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
    public async Task Activating_a_scene_with_an_action_dispatches_through_the_composed_host_and_accounts_for_the_action()
    {
        var adminId = await factory.CreateUserAsync("scene-runner", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
        Guid sceneId;
        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var now = factory.Clock.UtcNow;
            var deviceId = Guid.NewGuid();
            var source = new DeviceSource(Guid.NewGuid(), "scene-ext", "Light", "v1", now);
            dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Scene lamp", null, source, now));
            var scene = new Scene(Guid.NewGuid(), "Composed", null, null, null, true, adminId, now);
            scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, deviceId, "light.isOn", """{"kind":0,"boolValue":true}""", now));
            dbContext.Scenes.Add(scene);
            await dbContext.SaveChangesAsync();
            sceneId = scene.Id;
        }

        var response = await client.PostAsync($"/api/scenes/{sceneId}/activate", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = (await response.Content.ReadFromJsonAsync<SceneActivationResult>())!;
        (result.DispatchedActionCount + result.SkippedActions.Count).Should().Be(1);
    }

    [Fact]
    public async Task GetScenes_returns_empty_list_when_no_scenes_exist()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/scenes");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<SceneSummaryResponse>>();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateScene_returns_created_scene()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new CreateSceneRequest("Movie Night", "Dim lights for movies", null, null, true, []);

        var response = await client.PostAsJsonAsync("/api/scenes", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<SceneResponse>();
        created.Should().NotBeNull();
        created!.Name.Should().Be("Movie Night");
        created.Description.Should().Be("Dim lights for movies");
        created.IsEnabled.Should().BeTrue();
        created.Actions.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(true, true)]
    public async Task A_new_scene_runs_with_the_executors_permissions_unless_bypass_is_asked_for(bool? requested, bool stored)
    {
        await factory.SeedHouseholdMemberAsync();
        object request = requested is null
            ? new { name = "Evening", isEnabled = true, actions = Array.Empty<object>() }
            : new { name = "Evening", isEnabled = true, actions = Array.Empty<object>(), bypassExecutorPermissions = requested };

        var response = await client.PostAsJsonAsync("/api/scenes", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = (await response.Content.ReadFromJsonAsync<SceneResponse>())!;
        var read = (await client.GetFromJsonAsync<SceneResponse>($"/api/scenes/{created.Id}"))!;
        read.BypassExecutorPermissions.Should().Be(stored);
    }

    [Fact]
    public async Task An_update_that_omits_bypass_is_refused_and_leaves_a_bypassing_scene_as_it_was()
    {
        await factory.SeedHouseholdMemberAsync();
        var createResponse = await client.PostAsJsonAsync("/api/scenes",
            new { name = "Evening", isEnabled = true, actions = Array.Empty<object>(), bypassExecutorPermissions = true });
        var created = (await createResponse.Content.ReadFromJsonAsync<SceneResponse>())!;

        var omitted = await client.PutAsJsonAsync($"/api/scenes/{created.Id}",
            new { name = "Evening renamed", isEnabled = true, actions = Array.Empty<object>() });
        var stated = await client.PutAsJsonAsync($"/api/scenes/{created.Id}",
            new { name = "Evening kept", isEnabled = true, actions = Array.Empty<object>(), bypassExecutorPermissions = true });

        omitted.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        stated.StatusCode.Should().Be(HttpStatusCode.OK);
        var read = (await client.GetFromJsonAsync<SceneResponse>($"/api/scenes/{created.Id}"))!;
        read.Name.Should().Be("Evening kept");
        read.BypassExecutorPermissions.Should().BeTrue();
    }

    [Fact]
    public async Task CreateScene_with_a_null_action_element_returns_bad_request()
    {
        await factory.SeedHouseholdMemberAsync();

        var request = new CreateSceneRequest("Bad", null, null, null, true, new CreateSceneDeviceActionRequest[] { null! });

        var response = await client.PostAsJsonAsync("/api/scenes", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetScene_returns_scene_by_id()
    {
        await factory.SeedHouseholdMemberAsync();
        var createResponse = await client.PostAsJsonAsync("/api/scenes", new CreateSceneRequest("Bedtime", null, null, null, true, []));
        var created = await createResponse.Content.ReadFromJsonAsync<SceneResponse>();

        var response = await client.GetAsync($"/api/scenes/{created!.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var scene = await response.Content.ReadFromJsonAsync<SceneResponse>();
        scene.Should().NotBeNull();
        scene!.Id.Should().Be(created.Id);
        scene.Name.Should().Be("Bedtime");
    }

    [Fact]
    public async Task GetScene_returns_not_found_for_unknown_id()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync($"/api/scenes/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task UpdateScene_returns_updated_scene()
    {
        await factory.SeedHouseholdMemberAsync();
        var createResponse = await client.PostAsJsonAsync("/api/scenes", new CreateSceneRequest("Old Name", null, null, null, true, []));
        var created = await createResponse.Content.ReadFromJsonAsync<SceneResponse>();
        var updateRequest = new UpdateSceneRequest("New Name", "Updated description", null, "#ff0000", false, [], BypassExecutorPermissions: false);

        var response = await client.PutAsJsonAsync($"/api/scenes/{created!.Id}", updateRequest);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await response.Content.ReadFromJsonAsync<SceneResponse>();
        updated.Should().NotBeNull();
        updated!.Name.Should().Be("New Name");
        updated.Description.Should().Be("Updated description");
        updated.Color.Should().Be("#ff0000");
        updated.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task UpdateScene_returns_not_found_for_unknown_id()
    {
        await factory.SeedHouseholdMemberAsync();
        var updateRequest = new UpdateSceneRequest("Name", null, null, null, true, [], BypassExecutorPermissions: false);

        var response = await client.PutAsJsonAsync($"/api/scenes/{Guid.NewGuid()}", updateRequest);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteScene_returns_no_content()
    {
        await factory.SeedHouseholdMemberAsync();
        var createResponse = await client.PostAsJsonAsync("/api/scenes", new CreateSceneRequest("To Delete", null, null, null, true, []));
        var created = await createResponse.Content.ReadFromJsonAsync<SceneResponse>();

        var response = await client.DeleteAsync($"/api/scenes/{created!.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var getResponse = await client.GetAsync($"/api/scenes/{created.Id}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteScene_returns_not_found_for_unknown_id()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.DeleteAsync($"/api/scenes/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SetSceneEnabled_disables_scene()
    {
        await factory.SeedHouseholdMemberAsync();
        var createResponse = await client.PostAsJsonAsync("/api/scenes", new CreateSceneRequest("Toggle Scene", null, null, null, true, []));
        var created = await createResponse.Content.ReadFromJsonAsync<SceneResponse>();

        var response = await client.PutAsJsonAsync($"/api/scenes/{created!.Id}/enabled", new SetSceneEnabledRequest(false));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var getResponse = await client.GetAsync($"/api/scenes/{created.Id}");
        var scene = await getResponse.Content.ReadFromJsonAsync<SceneResponse>();
        scene!.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task SetSceneEnabled_returns_not_found_for_unknown_id()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PutAsJsonAsync($"/api/scenes/{Guid.NewGuid()}/enabled", new SetSceneEnabledRequest(true));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ActivateScene_returns_not_found_for_unknown_id()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsync($"/api/scenes/{Guid.NewGuid()}/activate", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetScenes_includes_newly_created_scene_in_list()
    {
        await factory.SeedHouseholdMemberAsync();
        var createResponse = await client.PostAsJsonAsync("/api/scenes", new CreateSceneRequest("Listed Scene", null, null, null, true, []));
        var created = await createResponse.Content.ReadFromJsonAsync<SceneResponse>();

        var response = await client.GetAsync("/api/scenes");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var scenes = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<SceneSummaryResponse>>();
        scenes.Should().ContainSingle(s => s.Id == created!.Id && s.Name == "Listed Scene");
    }
}
