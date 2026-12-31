using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class TakenNameApiTests(ReeveApiFactory factory) : IAsyncLifetime
{
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly List<WebApplicationFactory<Program>> derivedFactories = [];
    private CapturedLogEvents logs = null!;
    private HttpClient client = null!;

    public async ValueTask InitializeAsync()
    {
        await factory.ResetDatabaseAsync();
        var derived = factory.WithWebHostBuilder(builder => logs = CapturedLogEvents.Attach(builder));
        derivedFactories.Add(derived);
        client = derived.CreateClient();
        TestAuthHandler.UserId = await factory.CreateUserAsync("renamer", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
    }

    public async ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        client.Dispose();
        foreach (var derived in derivedFactories)
        {
            await derived.DisposeAsync();
        }
    }

    [Fact]
    public async Task Renaming_a_scene_to_a_taken_name_answers_409()
    {
        await CreateSceneAsync("Evening");
        var other = await CreateSceneAsync("Morning");

        var response = await RenameSceneAsync(other, "Evening");

        await AssertTakenAsync(response, "A scene with that name already exists.", "IX_scenes_Name");
    }

    [Fact]
    public async Task Two_scenes_renamed_to_one_name_at_once_leave_one_refused_with_409()
    {
        var first = await CreateSceneAsync("First");
        var second = await CreateSceneAsync("Second");

        var responses = await Task.WhenAll(RenameSceneAsync(first, "Shared"), RenameSceneAsync(second, "Shared"));

        responses.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
    }

    [Fact]
    public async Task Renaming_a_role_to_a_taken_name_answers_409()
    {
        await CreateRoleAsync("Gardeners");
        var other = await CreateRoleAsync("Cooks");

        var response = await RenameRoleAsync(other, "gardeners");

        await AssertTakenAsync(response, "A role with the same name already exists.", "IX_roles_NormalizedName");
    }

    [Fact]
    public async Task Two_roles_renamed_to_one_name_at_once_leave_one_refused_with_409()
    {
        var first = await CreateRoleAsync("First");
        var second = await CreateRoleAsync("Second");

        var responses = await Task.WhenAll(RenameRoleAsync(first, "Shared"), RenameRoleAsync(second, "Shared"));

        responses.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
    }

    [Fact]
    public async Task A_problem_a_controller_answers_names_the_path_and_the_trace()
    {
        var path = $"/api/scenes/{Guid.NewGuid()}";

        var response = await client.PutAsJsonAsync(path, new UpdateSceneRequest("Nothing", null, null, null, true, [], false));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("instance").GetString().Should().Be(path);
        body.GetProperty("traceId").GetString().Should().NotBeNullOrEmpty();
    }

    private async Task<Guid> CreateSceneAsync(string name)
    {
        var response = await client.PostAsJsonAsync("/api/scenes", new CreateSceneRequest(name, null, null, null, true, []));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SceneResponse>())!.Id;
    }

    private Task<HttpResponseMessage> RenameSceneAsync(Guid id, string name) =>
        client.PutAsJsonAsync($"/api/scenes/{id}", new UpdateSceneRequest(name, null, null, null, true, [], false));

    private async Task<Guid> CreateRoleAsync(string name)
    {
        var response = await client.PostAsJsonAsync("/api/admin/roles", new CreateAdminRoleRequest(name, "A role", []));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AdminRoleResponse>())!.Id;
    }

    private Task<HttpResponseMessage> RenameRoleAsync(Guid id, string name) =>
        client.PutAsJsonAsync($"/api/admin/roles/{id}", new UpdateAdminRoleRequest(name, "A role", []));

    private async Task AssertTakenAsync(HttpResponseMessage response, string detail, string constraint)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("detail").GetString().Should().Be(detail);
        body.Should().NotContain(constraint);
        logs.Lines.Should().Contain(line => line.Contains(constraint, StringComparison.Ordinal) && line.Contains("mapped to 409", StringComparison.Ordinal));
    }
}
