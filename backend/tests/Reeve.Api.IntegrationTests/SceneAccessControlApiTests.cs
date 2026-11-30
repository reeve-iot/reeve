using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class SceneAccessControlApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public SceneAccessControlApiTests(ReeveApiFactory factory)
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
    public async Task Revoking_scene_access_hides_it_and_403s_activation_until_regranted()
    {
        var adminId = await factory.CreateUserAsync("scene-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var memberId = await factory.CreateUserAsync("family-member", SeedIds.HouseholdMemberRoleId);

        TestAuthHandler.UserId = adminId;
        var createResponse = await client.PostAsJsonAsync(
            "/api/scenes",
            new CreateSceneRequest("Movie", null, null, null, IsEnabled: true, Array.Empty<CreateSceneDeviceActionRequest>()));
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var sceneId = (await createResponse.Content.ReadFromJsonAsync<SceneResponse>())!.Id;

        TestAuthHandler.UserId = memberId;
        (await ListSceneIdsAsync()).Should().Contain(sceneId, "by default a scene is visible to everyone who can see scenes");
        (await client.PostAsync($"/api/scenes/{sceneId}/activate", null)).StatusCode.Should().Be(HttpStatusCode.OK,
            "a scene viewer may run a scene exposed to them without holding scenes.manage (activation is gated by the per-scene ACL, not scenes.manage)");

        TestAuthHandler.UserId = adminId;
        var revoke = await client.PutAsJsonAsync(
            $"/api/admin/users/{memberId}/scene-access/{sceneId}",
            new UpdateUserSceneAccessRequest("Hidden"));
        revoke.StatusCode.Should().Be(HttpStatusCode.OK);
        (await revoke.Content.ReadFromJsonAsync<UserSceneAccessResponse>())!.CanAccess.Should().BeFalse();

        TestAuthHandler.UserId = memberId;
        (await ListSceneIdsAsync()).Should().NotContain(sceneId, "a revoked scene must not appear in the member's list");
        (await client.PostAsync($"/api/scenes/{sceneId}/activate", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "a user without access to a scene cannot activate it");

        TestAuthHandler.UserId = adminId;
        (await client.PutAsJsonAsync(
            $"/api/admin/users/{memberId}/scene-access/{sceneId}",
            new UpdateUserSceneAccessRequest(null))).StatusCode.Should().Be(HttpStatusCode.OK);

        TestAuthHandler.UserId = memberId;
        (await ListSceneIdsAsync()).Should().Contain(sceneId);
        (await client.PostAsync($"/api/scenes/{sceneId}/activate", null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<IReadOnlyCollection<Guid>> ListSceneIdsAsync()
    {
        var response = await client.GetAsync("/api/scenes");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var scenes = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<SceneSummaryResponse>>();
        return scenes!.Select(s => s.Id).ToArray();
    }
}
