using System.Net;
using System.Net.Http.Json;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.ObjectStorage;
using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class BlueprintInstallPermissionTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public BlueprintInstallPermissionTests(ReeveApiFactory factory)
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
    public async Task Install_Endpoints_Return_Exactly_403_When_BlueprintsInstall_Missing()
    {
        await factory.SeedHouseholdMemberAsync();

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.BlueprintsInstall);

        var fakeInstallationId = Guid.NewGuid();
        var fakeRepoId = Guid.NewGuid();

        var endpoints = new (string Description, Func<HttpClient, Task<HttpResponseMessage>> Call)[]
        {
            ("POST /api/blueprints/{repoId}/{id}/install-with-inputs",
                c => c.PostAsJsonAsync($"/api/blueprints/{fakeRepoId}/perm-bp/install-with-inputs",
                    new InstallBlueprintWithInputsRequest("1.0.0", null, null, null))),

            ("GET /api/blueprint-installations",
                c => c.GetAsync("/api/blueprint-installations")),

            ("GET /api/blueprint-installations/{id}",
                c => c.GetAsync($"/api/blueprint-installations/{fakeInstallationId}")),

            ("POST /api/blueprint-installations/{id}/update",
                c => c.PostAsync($"/api/blueprint-installations/{fakeInstallationId}/update", null)),

            ("GET /api/blueprint-installations/{id}/binding-errors",
                c => c.GetAsync($"/api/blueprint-installations/{fakeInstallationId}/binding-errors")),

            ("POST /api/blueprint-installations/{id}/repair",
                c => c.PostAsJsonAsync($"/api/blueprint-installations/{fakeInstallationId}/repair",
                    new RepairInstallationRequest(new Dictionary<string, object?>()))),

            ("POST /api/blueprint-installations/validate-all",
                c => c.PostAsync("/api/blueprint-installations/validate-all", null)),
        };

        foreach (var (description, call) in endpoints)
        {
            var response = await call(client);
            response.StatusCode.Should().Be(
                HttpStatusCode.Forbidden,
                $"authenticated user missing `blueprints.install` must get 403 (not 401, not 200) from {description}");
        }
    }

    [Fact]
    public async Task Install_PowerUser_With_BlueprintsInstall_Succeeds()
    {
        await factory.SeedPowerUserAsync();

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.UsersManage);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.RolesManage);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.BlueprintsRepositoriesManage);

        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "poweruser-bp",
            "1.0.0",
            "PowerUser Tier Blueprint");

        var installResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/poweruser-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null));

        installResponse.StatusCode.Should().Be(
            HttpStatusCode.OK,
            "PowerUser holds `blueprints.install` and the controller policy is `blueprints.install`");

        var listResponse = await client.GetAsync("/api/blueprint-installations");
        listResponse.StatusCode.Should().Be(
            HttpStatusCode.OK,
            "management endpoints share the install tier — a PowerUser with `blueprints.install` must be able to list installations");
    }

    [Fact]
    public async Task CreateRepository_Without_RepositoriesManage_Returns_403()
    {
        await factory.SeedHouseholdMemberAsync();

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.BlueprintsRepositoriesManage);

        var addRequest = new AddBlueprintRepositoryRequest(
            "Test Repo",
            "https://github.com/test/blueprints",
            "main",
            "Community",
            null);

        var response = await client.PostAsJsonAsync("/api/blueprints/repositories", addRequest);

        response.StatusCode.Should().Be(
            HttpStatusCode.Forbidden,
            "creating a blueprint repository must require admin-tier `blueprints.repositories.manage` even for users with `blueprints.install`");
    }

    [Fact]
    public async Task DeleteRepository_Without_RepositoriesManage_Returns_403()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.BlueprintsRepositoriesManage);

        var response = await client.DeleteAsync($"/api/blueprints/repositories/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(
            HttpStatusCode.Forbidden,
            "deleting a blueprint repository must require admin-tier `blueprints.repositories.manage`");
    }

    [Fact]
    public async Task UpdateRepository_Without_RepositoriesManage_Returns_403()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.BlueprintsRepositoriesManage);

        var patchRequest = new UpdateBlueprintRepositoryRequest("Renamed", null, null, null, null);
        var response = await client.PatchAsJsonAsync(
            $"/api/blueprints/repositories/{Guid.NewGuid()}",
            patchRequest);

        response.StatusCode.Should().Be(
            HttpStatusCode.Forbidden,
            "patching a blueprint repository must require admin-tier `blueprints.repositories.manage`");
    }

    [Fact]
    public async Task SyncRepository_Without_RepositoriesManage_Returns_403()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.BlueprintsRepositoriesManage);

        var response = await client.PostAsync(
            $"/api/blueprints/repositories/{Guid.NewGuid()}/sync",
            content: null);

        response.StatusCode.Should().Be(
            HttpStatusCode.Forbidden,
            "syncing a blueprint repository must require admin-tier `blueprints.repositories.manage`");
    }

    [Fact]
    public async Task ListRepositories_Without_RepositoriesManage_Returns_403()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.BlueprintsRepositoriesManage);

        var response = await client.GetAsync("/api/blueprints/repositories");

        response.StatusCode.Should().Be(
            HttpStatusCode.Forbidden,
            "listing repositories sits on the same controller-level admin gate; the install tier does not grant repository visibility");
    }

    private async Task<(Guid repoId, Guid entryId)> SeedRepositoryAndCacheEntryAsync(
        string blueprintId,
        string version,
        string displayName)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Persistence.ReeveDbContext>();

        var repoId = Guid.NewGuid();
        var repo = new Reeve.Domain.Entities.BlueprintRepository(
            repoId,
            "Test Repo",
            "https://github.com/test/blueprints",
            "main",
            "/",
            null,
            true,
            Reeve.Domain.Entities.BlueprintTrustLevel.Community,
            TestAuthHandler.UserId,
            factory.Clock.UtcNow);
        db.BlueprintRepositories.Add(repo);

        var manifestEntry = new
        {
            id = blueprintId,
            name = displayName,
            version,
            file = $"{blueprintId}.json",
            checksum = "checksum",
            tags = Array.Empty<string>(),
            author = "Test Author",
            description = $"Seed for {displayName}",
        };

        var workflowExport = new WorkflowExportDto(
            "1.0",
            factory.Clock.UtcNow,
            displayName,
            null,
            SeededWorkflow.StartOnly,
            null,
            null);

        var entryId = Guid.NewGuid();
        var entry = new Reeve.Domain.Entities.BlueprintCacheEntry(
            entryId,
            repoId,
            blueprintId,
            version,
            "sha256-bp",
            false,
            factory.Clock.UtcNow);
        db.BlueprintCacheEntries.Add(entry);

        await db.SaveChangesAsync();

        var objectStorageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
        var cacheStorage = objectStorageProvider.ForCore("blueprint-cache");
        await cacheStorage.PutBytesAsync(entry.ManifestKey,
            Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(manifestEntry)), options: null);
        await cacheStorage.PutBytesAsync(entry.ContentKey,
            Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(workflowExport)), options: null);

        return (repoId, entryId);
    }
}
