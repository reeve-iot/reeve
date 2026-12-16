using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class BlueprintApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public BlueprintApiTests(ReeveApiFactory factory)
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
    public async Task GetRepositories_returns_enabled_official_repository_by_default()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/blueprints/repositories");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintRepositoryDto>>();
        result.Should().ContainSingle(r => r.Name == "Reeve Official Blueprints" && r.Enabled && r.TrustLevel == "Verified");
    }

    [Fact]
    public async Task AddRepository_creates_repository_successfully()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new AddBlueprintRepositoryRequest(
            "Test Repo",
            "https://github.com/test/blueprints",
            "main",
            "Community",
            null);

        var response = await client.PostAsJsonAsync("/api/blueprints/repositories", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<BlueprintRepositoryDto>();
        created.Should().NotBeNull();
        created!.Name.Should().Be("Test Repo");
        created.Url.Should().Be("https://github.com/test/blueprints");
        created.Branch.Should().Be("main");
        created.TrustLevel.Should().Be("Community");
        created.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task AddRepository_returns_bad_request_for_non_github_gitlab_url()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new AddBlueprintRepositoryRequest(
            "Bad Repo",
            "https://bitbucket.org/test/blueprints",
            "main",
            "Community",
            null);

        var response = await client.PostAsJsonAsync("/api/blueprints/repositories", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AddRepository_accepts_custom_raw_url_template()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new AddBlueprintRepositoryRequest(
            "Custom Repo",
            "https://my-selfhosted-git.local/repo",
            "main",
            "Verified",
            "https://my-selfhosted-git.local/raw/{branch}/{path}");

        var response = await client.PostAsJsonAsync("/api/blueprints/repositories", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<BlueprintRepositoryDto>();
        created!.RawUrlTemplate.Should().Be("https://my-selfhosted-git.local/raw/{branch}/{path}");
    }

    [Fact]
    public async Task GetRepositories_returns_repository_after_adding()
    {
        await factory.SeedHouseholdMemberAsync();
        var request = new AddBlueprintRepositoryRequest("Repo A", "https://github.com/org/repo", "main", "Community");
        await client.PostAsJsonAsync("/api/blueprints/repositories", request);

        var response = await client.GetAsync("/api/blueprints/repositories");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintRepositoryDto>>();
        result.Should().Contain(r => r.Name == "Repo A");
    }

    [Fact]
    public async Task DeleteRepository_removes_empty_repository()
    {
        await factory.SeedHouseholdMemberAsync();
        var createResponse = await client.PostAsJsonAsync("/api/blueprints/repositories",
            new AddBlueprintRepositoryRequest("To Delete", "https://github.com/org/repo", "main", "Community"));
        var created = await createResponse.Content.ReadFromJsonAsync<BlueprintRepositoryDto>();

        var deleteResponse = await client.DeleteAsync($"/api/blueprints/repositories/{created!.Id}");

        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var listResponse = await client.GetAsync("/api/blueprints/repositories");
        var repos = await listResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintRepositoryDto>>();
        repos.Should().NotContain(r => r.Id == created.Id);
    }

    [Fact]
    public async Task DeleteRepository_with_installations_removes_it_and_leaves_them_for_a_blueprint_that_left_the_catalogue()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "installed-bp", "1.0.0", name: "Installed Blueprint",
            contentJson: BuildMinimalWorkflowJson("Installed Blueprint"));

        var installRequest = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        var installResponse = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/installed-bp/install-with-inputs", installRequest);
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var deleteResponse = await client.DeleteAsync($"/api/blueprints/repositories/{repoId}");

        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var listResponse = await client.GetAsync("/api/blueprints/repositories");
        var repos = await listResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintRepositoryDto>>();
        repos.Should().NotContain(r => r.Id == repoId);
        using var scope = factory.Services.CreateScope();
        var installation = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().BlueprintInstallations
            .SingleAsync(i => i.RepositoryId == repoId && i.BlueprintId == "installed-bp");
        var updateResponse = await client.PostAsync($"/api/blueprint-installations/{installation.Id}/update", null);
        updateResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteRepository_keeps_installation_provenance()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "provenance-bp", "1.0.0", name: "Provenance Blueprint",
            contentJson: BuildMinimalWorkflowJson("Provenance Blueprint"));

        var installRequest = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        await client.PostAsJsonAsync($"/api/blueprints/{repoId}/provenance-bp/install-with-inputs", installRequest);

        await client.DeleteAsync($"/api/blueprints/repositories/{repoId}");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var installations = await db.BlueprintInstallations
            .Where(i => i.RepositoryId == repoId && i.BlueprintId == "provenance-bp")
            .ToListAsync();
        installations.Should().HaveCount(1);
        installations.First().InstalledVersion.Should().Be("1.0.0");

        var updatesResponse = await client.GetAsync("/api/blueprints/updates");
        updatesResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task DeleteRepository_returns_not_found_for_unknown_id()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.DeleteAsync($"/api/blueprints/repositories/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task UpdateRepository_patches_name_and_enabled()
    {
        await factory.SeedHouseholdMemberAsync();
        var createResponse = await client.PostAsJsonAsync("/api/blueprints/repositories",
            new AddBlueprintRepositoryRequest("Old Name", "https://github.com/org/repo", "main", "Community"));
        var created = await createResponse.Content.ReadFromJsonAsync<BlueprintRepositoryDto>();

        var patchRequest = new UpdateBlueprintRepositoryRequest("New Name", null, null, null, false);
        var patchResponse = await client.PatchAsJsonAsync($"/api/blueprints/repositories/{created!.Id}", patchRequest);

        patchResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await patchResponse.Content.ReadFromJsonAsync<BlueprintRepositoryDto>();
        updated!.Name.Should().Be("New Name");
        updated.Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task UpdateRepository_returns_not_found_for_unknown_id()
    {
        await factory.SeedHouseholdMemberAsync();
        var patchRequest = new UpdateBlueprintRepositoryRequest("Name", null, null, null, true);

        var response = await client.PatchAsJsonAsync($"/api/blueprints/repositories/{Guid.NewGuid()}", patchRequest);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SyncRepository_returns_accepted()
    {
        await factory.SeedHouseholdMemberAsync();
        var createResponse = await client.PostAsJsonAsync("/api/blueprints/repositories",
            new AddBlueprintRepositoryRequest("Sync Repo", "https://github.com/org/repo", "main", "Community"));
        var created = await createResponse.Content.ReadFromJsonAsync<BlueprintRepositoryDto>();

        var response = await client.PostAsync($"/api/blueprints/repositories/{created!.Id}/sync", null);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task SyncRepository_returns_not_found_for_unknown_id()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PostAsync($"/api/blueprints/repositories/{Guid.NewGuid()}/sync", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SyncRepository_fetches_manifest_and_blueprints_from_raw_http()
    {
        await factory.SeedHouseholdMemberAsync();
        var firstContent = BuildMinimalWorkflowJson("Motion Lights");
        var secondContent = BuildMinimalWorkflowJson("Leak Alarm");
        var manifest = BuildManifestJson(
            ("motion-lights", "Motion Lights", "1.0.0", "blueprints/motion.json", Sha256(firstContent), new[] { "lighting" }),
            ("leak-alarm", "Leak Alarm", "1.0.0", "blueprints/leak.json", Sha256(secondContent), new[] { "safety" }));
        factory.BlueprintHttpResponder = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return Task.FromResult(path switch
            {
                "/raw/main/reeve-blueprints.json" => JsonResponse(manifest),
                "/raw/main/blueprints/motion.json" => JsonResponse(firstContent),
                "/raw/main/blueprints/leak.json" => JsonResponse(secondContent),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request }
            });
        };
        var createResponse = await client.PostAsJsonAsync("/api/blueprints/repositories",
            new AddBlueprintRepositoryRequest(
                "Raw Repo",
                "https://custom-git.example/org/blueprints",
                "main",
                "Verified",
                "https://blueprints.test/raw/{branch}/{path}"));
        var created = await createResponse.Content.ReadFromJsonAsync<BlueprintRepositoryDto>();

        var syncResponse = await client.PostAsync($"/api/blueprints/repositories/{created!.Id}/sync", null);
        var listResponse = await client.GetAsync("/api/blueprints");

        syncResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var result = await listResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintSummaryDto>>();
        result.Should().Contain(r => r.BlueprintId == "motion-lights" && !r.IsTampered);
        result.Should().Contain(r => r.BlueprintId == "leak-alarm" && !r.IsTampered);
    }

    [Fact]
    public async Task SyncRepository_marks_invalid_manifest_schema_as_error()
    {
        await factory.SeedHouseholdMemberAsync();
        factory.BlueprintHttpResponder = (request, _) => Task.FromResult(JsonResponse("""{"schemaVersion":2,"blueprints":[]}"""));
        var createResponse = await client.PostAsJsonAsync("/api/blueprints/repositories",
            new AddBlueprintRepositoryRequest(
                "Invalid Manifest Repo",
                "https://custom-git.example/org/blueprints",
                "main",
                "Community",
                "https://blueprints.test/raw/{branch}/{path}"));
        var created = await createResponse.Content.ReadFromJsonAsync<BlueprintRepositoryDto>();

        var syncResponse = await client.PostAsync($"/api/blueprints/repositories/{created!.Id}/sync", null);
        var reposResponse = await client.GetAsync("/api/blueprints/repositories");

        syncResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var repos = await reposResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintRepositoryDto>>();
        var repo = repos.Should().ContainSingle(r => r.Id == created.Id).Subject;
        repo.LastSyncStatus.Should().Be("Error");
        repo.LastSyncError.Should().Contain("schemaVersion must be 1");
    }

    [Fact]
    public async Task SyncRepository_checksum_mismatch_marks_entry_tampered_and_install_returns_400()
    {
        await factory.SeedHouseholdMemberAsync();
        var content = BuildMinimalWorkflowJson("Tampered");
        var manifest = BuildManifestJson(
            ("tampered", "Tampered", "1.0.0", "tampered.json", "sha256:0000000000000000000000000000000000000000000000000000000000000000", Array.Empty<string>()));
        factory.BlueprintHttpResponder = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return Task.FromResult(path switch
            {
                "/raw/main/reeve-blueprints.json" => JsonResponse(manifest),
                "/raw/main/tampered.json" => JsonResponse(content),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request }
            });
        };
        var createResponse = await client.PostAsJsonAsync("/api/blueprints/repositories",
            new AddBlueprintRepositoryRequest(
                "Tamper Repo",
                "https://custom-git.example/org/blueprints",
                "main",
                "Community",
                "https://blueprints.test/raw/{branch}/{path}"));
        var created = await createResponse.Content.ReadFromJsonAsync<BlueprintRepositoryDto>();

        await client.PostAsync($"/api/blueprints/repositories/{created!.Id}/sync", null);
        var detailsResponse = await client.GetAsync($"/api/blueprints/{created.Id}/tampered");
        var installResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/{created.Id}/tampered/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null));

        detailsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var details = await detailsResponse.Content.ReadFromJsonAsync<BlueprintDetailsDto>();
        details!.IsTampered.Should().BeTrue();
        installResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ListBlueprints_returns_empty_when_no_cache_entries_exist()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/blueprints");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintSummaryDto>>();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task ListBlueprints_returns_cached_blueprints()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync("my-blueprint", "1.0.0");

        var response = await client.GetAsync("/api/blueprints");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintSummaryDto>>();
        result.Should().HaveCount(1);
        result!.First().BlueprintId.Should().Be("my-blueprint");
        result.First().RepositoryId.Should().Be(repoId);
        result.First().Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task ListBlueprints_filters_by_repoId()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId1, _) = await SeedRepositoryAndCacheEntryAsync("blueprint-a", "1.0.0", repoName: "Repo 1");
        await SeedRepositoryAndCacheEntryAsync("blueprint-b", "1.0.0", repoName: "Repo 2");

        var response = await client.GetAsync($"/api/blueprints?repoId={repoId1}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintSummaryDto>>();
        result.Should().HaveCount(1);
        result!.First().BlueprintId.Should().Be("blueprint-a");
    }

    [Fact]
    public async Task ListBlueprints_filters_by_tag()
    {
        await factory.SeedHouseholdMemberAsync();
        await SeedRepositoryAndCacheEntryAsync("tagged-bp", "1.0.0", tags: ["lighting", "scenes"]);
        await SeedRepositoryAndCacheEntryAsync("untagged-bp", "1.0.0", repoName: "Repo 2", tags: ["security"]);

        var response = await client.GetAsync("/api/blueprints?tag=lighting");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintSummaryDto>>();
        result.Should().HaveCount(1);
        result!.First().BlueprintId.Should().Be("tagged-bp");
    }

    [Fact]
    public async Task ListBlueprints_filters_by_search()
    {
        await factory.SeedHouseholdMemberAsync();
        await SeedRepositoryAndCacheEntryAsync("bp-motion", "1.0.0", name: "Motion Detector");
        await SeedRepositoryAndCacheEntryAsync("bp-light", "1.0.0", repoName: "Repo 2", name: "Smart Light");

        var response = await client.GetAsync("/api/blueprints?search=motion");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintSummaryDto>>();
        result.Should().HaveCount(1);
        result!.First().Name.Should().Be("Motion Detector");
    }

    [Fact]
    public async Task GetBlueprintDetails_returns_details()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, entryId) = await SeedRepositoryAndCacheEntryAsync("detail-bp", "2.0.0", name: "Detail Blueprint");

        var response = await client.GetAsync($"/api/blueprints/{repoId}/detail-bp");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<BlueprintDetailsDto>();
        result.Should().NotBeNull();
        result!.BlueprintId.Should().Be("detail-bp");
        result.Version.Should().Be("2.0.0");
        result.Name.Should().Be("Detail Blueprint");
        result.RepositoryId.Should().Be(repoId);
        result.HasCSharpScriptNodes.Should().BeFalse();
    }

    [Fact]
    public async Task GetBlueprintDetails_returns_not_found_for_unknown_blueprint()
    {
        await factory.SeedHouseholdMemberAsync();
        var repoId = Guid.NewGuid();

        var response = await client.GetAsync($"/api/blueprints/{repoId}/nonexistent-bp");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task InstallBlueprint_installs_workflow_and_returns_response()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "install-bp", "1.0.0", name: "Install Blueprint",
            contentJson: BuildMinimalWorkflowJson("Install Blueprint"));

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        var response = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/install-bp/install-with-inputs", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<InstallBlueprintResponse>();
        result.Should().NotBeNull();
        result!.WorkflowName.Should().Contain("Install Blueprint");
        result.RequiresScriptApproval.Should().BeFalse();
        result.ScriptNodeIds.Should().BeEmpty();
    }

    [Fact]
    public async Task InstallBlueprint_with_new_name_overrides_workflow_name()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "rename-bp", "1.0.0", name: "Original Blueprint",
            contentJson: BuildMinimalWorkflowJson("Original Blueprint"));

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, "My Custom Name", null);
        var response = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/rename-bp/install-with-inputs", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<InstallBlueprintResponse>();
        result!.WorkflowName.Should().Be("My Custom Name");
    }

    [Fact]
    public async Task InstallBlueprint_returns_not_found_for_unknown_blueprint()
    {
        await factory.SeedHouseholdMemberAsync();
        var repoId = Guid.NewGuid();
        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);

        var response = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/nonexistent/install-with-inputs", request);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task InstallBlueprint_returns_bad_request_for_tampered_blueprint()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync("tampered-bp", "1.0.0", isTampered: true);

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        var response = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/tampered-bp/install-with-inputs", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task InstallBlueprint_community_blueprint_with_csharp_returns_403_without_approve()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "csharp-bp", "1.0.0",
            contentJson: BuildWorkflowJsonWithCSharpNode(),
            trustLevel: BlueprintTrustLevel.Community);

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null, ApproveScripts: false);
        var response = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/csharp-bp/install-with-inputs", request);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task InstallBlueprint_community_blueprint_with_csharp_succeeds_with_approve()
    {
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantWorkflowsScriptingAsync();
        using var scriptPlugin = ScriptPluginBlockFactory.RegisterIn(factory.Services.GetRequiredService<WorkflowBlockRegistry>());
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "csharp-approved-bp", "1.0.0",
            contentJson: BuildWorkflowJsonWithCSharpNode(),
            trustLevel: BlueprintTrustLevel.Community);

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null, ApproveScripts: true);
        var response = await client.PostAsJsonAsync($"/api/blueprints/{repoId}/csharp-approved-bp/install-with-inputs", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<InstallBlueprintResponse>())!.VersionPublished
            .Should().BeTrue("an approved script that compiles is published after the install commits");
    }

    [Fact]
    public async Task InstallBlueprint_returns_400_with_missing_input_name_when_a_required_input_is_not_bound()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "required-input-bp", "1.0.0",
            name: "Required Input Blueprint",
            contentJson: BuildWorkflowJsonWithRequiredInput("Required Input Blueprint", "target_device"));

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        var response = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/required-input-bp/install-with-inputs", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "an install that leaves a required input unbound must surface a structured 400 (not a framework 500)");

        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.Should().NotBeNull("a structured problem-details body is required");
        problem!.Status.Should().Be(StatusCodes.Status400BadRequest);
        problem.Detail.Should().NotBeNullOrEmpty();
        problem.Detail!.Should().Contain("target_device",
            "DoD-2 requires the error body to list the missing input name so the operator knows which binding is missing");
        problem.Detail.Should().Contain("input.required",
            "the validation error code identifies why the input failed");
    }

    [Fact]
    public async Task CheckForUpdates_returns_empty_when_no_installations()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/blueprints/updates");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<UpdateAvailableDto>>();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task CheckForUpdates_returns_update_when_newer_version_in_cache()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "updatable-bp", "2.0.0",
            contentJson: BuildMinimalWorkflowJson("Updatable Blueprint"));

        var installRequest = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        await client.PostAsJsonAsync($"/api/blueprints/{repoId}/updatable-bp/install-with-inputs", installRequest);

        await UpdateCacheEntryVersionAsync(repoId, "updatable-bp", "3.0.0");

        var response = await client.GetAsync("/api/blueprints/updates");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updates = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<UpdateAvailableDto>>();
        updates.Should().HaveCount(1);
        updates!.First().BlueprintId.Should().Be("updatable-bp");
        updates.First().InstalledVersion.Should().Be("2.0.0");
        updates.First().LatestVersion.Should().Be("3.0.0");
    }

    [Fact]
    public async Task Endpoints_return_unauthorized_without_authentication()
    {
        TestAuthHandler.UserId = Guid.Empty;

        var getReposResponse = await client.GetAsync("/api/blueprints/repositories");
        getReposResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var getBlueprintsResponse = await client.GetAsync("/api/blueprints");
        getBlueprintsResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task FullLifecycle_register_sync_install_checkUpdates_update_blockedDelete()
    {
        await factory.SeedHouseholdMemberAsync();

        var v1Content = BuildMinimalWorkflowJson("Lifecycle Blueprint");
        var v1Checksum = Sha256(v1Content);

        factory.BlueprintHttpResponder = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            return Task.FromResult(path switch
            {
                "/raw/main/reeve-blueprints.json" => JsonResponse(BuildManifestJson(
                    ("lifecycle-bp", "Lifecycle Blueprint", "1.0.0", "lifecycle.json", v1Checksum, ["automation"]))),
                "/raw/main/lifecycle.json" => JsonResponse(v1Content),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request }
            });
        };

        var createResponse = await client.PostAsJsonAsync("/api/blueprints/repositories",
            new AddBlueprintRepositoryRequest("Lifecycle Repo", "https://custom-git.example/org/lc",
                "main", "Verified", "https://blueprints.test/raw/{branch}/{path}"));
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var repo = await createResponse.Content.ReadFromJsonAsync<BlueprintRepositoryDto>();

        var syncResponse = await client.PostAsync($"/api/blueprints/repositories/{repo!.Id}/sync", null);
        syncResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var listResponse = await client.GetAsync($"/api/blueprints?repoId={repo.Id}");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var listed = await listResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintSummaryDto>>();
        listed.Should().ContainSingle(b => b.BlueprintId == "lifecycle-bp" && b.Version == "1.0.0" && !b.IsTampered);

        var detailsResponse = await client.GetAsync($"/api/blueprints/{repo.Id}/lifecycle-bp");
        detailsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var details = await detailsResponse.Content.ReadFromJsonAsync<BlueprintDetailsDto>();
        details!.Version.Should().Be("1.0.0");
        details.IsTampered.Should().BeFalse();

        var installResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/{repo.Id}/lifecycle-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null));
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var installed = await installResponse.Content.ReadFromJsonAsync<InstallBlueprintResponse>();
        installed!.WorkflowId.Should().NotBeEmpty();

        var updatesBeforeResponse = await client.GetAsync("/api/blueprints/updates");
        var updatesBefore = await updatesBeforeResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<UpdateAvailableDto>>();
        updatesBefore.Should().BeEmpty();

        await UpdateCacheEntryVersionAsync(repo.Id, "lifecycle-bp", "2.0.0");

        var updatesAfterResponse = await client.GetAsync("/api/blueprints/updates");
        var updatesAfter = await updatesAfterResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<UpdateAvailableDto>>();
        updatesAfter.Should().ContainSingle(u => u.BlueprintId == "lifecycle-bp" && u.InstalledVersion == "1.0.0" && u.LatestVersion == "2.0.0");

        var updateInstallResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/{repo.Id}/lifecycle-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, "Lifecycle Blueprint Updated", null));
        updateInstallResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var allInstallations = await db.BlueprintInstallations
            .Where(i => i.RepositoryId == repo.Id && i.BlueprintId == "lifecycle-bp")
            .OrderBy(i => i.InstalledUtc)
            .ToListAsync();
        allInstallations.Should().HaveCount(2);
        allInstallations.Should().Contain(i => i.InstalledVersion == "1.0.0");
        allInstallations.Should().Contain(i => i.InstalledVersion == "2.0.0");

        var uninstallFirstResponse = await client.DeleteAsync($"/api/blueprints/installations/{allInstallations[0].Id}");
        uninstallFirstResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var deleteRepoResponse = await client.DeleteAsync($"/api/blueprints/repositories/{repo.Id}");
        deleteRepoResponse.StatusCode.Should().Be(HttpStatusCode.NoContent,
            "a repository delete does not wait for the installation that remains");

        var listReposAfterDelete = await client.GetAsync("/api/blueprints/repositories");
        var reposAfterDelete = await listReposAfterDelete.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintRepositoryDto>>();
        reposAfterDelete.Should().NotContain(r => r.Id == repo.Id);
    }

    [Fact]
    public async Task ListBlueprints_excludes_blueprints_from_disabled_repository()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync("disabled-bp", "1.0.0", name: "Disabled Repo Blueprint");

        var patchRequest = new UpdateBlueprintRepositoryRequest(null, null, null, null, false);
        await client.PatchAsJsonAsync($"/api/blueprints/repositories/{repoId}", patchRequest);

        var listResponse = await client.GetAsync("/api/blueprints");

        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await listResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintSummaryDto>>();
        result.Should().NotContain(b => b.RepositoryId == repoId);
    }

    [Fact]
    public async Task ListBlueprints_disabled_repository_does_not_prevent_update_checks_on_existing_installations()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "disable-test-bp", "1.0.0", name: "Disable Test Blueprint",
            contentJson: BuildMinimalWorkflowJson("Disable Test Blueprint"));

        var installResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/disable-test-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null));
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        await client.PatchAsJsonAsync($"/api/blueprints/repositories/{repoId}",
            new UpdateBlueprintRepositoryRequest(null, null, null, null, false));

        var updatesResponse = await client.GetAsync("/api/blueprints/updates");
        updatesResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var installations = await db.BlueprintInstallations
            .Where(i => i.RepositoryId == repoId)
            .ToListAsync();
        installations.Should().HaveCount(1);
        installations.First().InstalledVersion.Should().Be("1.0.0");
    }

    [Fact]
    public async Task SyncRepository_network_failure_marks_repo_as_error_and_returns_accepted()
    {
        await factory.SeedHouseholdMemberAsync();
        factory.BlueprintHttpResponder = (request, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("Simulated network failure"));

        var createResponse = await client.PostAsJsonAsync("/api/blueprints/repositories",
            new AddBlueprintRepositoryRequest("Network Fail Repo", "https://custom-git.example/org/netfail",
                "main", "Community", "https://blueprints.test/raw/{branch}/{path}"));
        var created = await createResponse.Content.ReadFromJsonAsync<BlueprintRepositoryDto>();

        var syncResponse = await client.PostAsync($"/api/blueprints/repositories/{created!.Id}/sync", null);
        syncResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var reposResponse = await client.GetAsync("/api/blueprints/repositories");
        var repos = await reposResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintRepositoryDto>>();
        var repo = repos.Should().Contain(r => r.Id == created.Id).Subject;
        repo.LastSyncStatus.Should().Be("Error");
        repo.LastSyncError.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task SyncRepository_network_failure_does_not_corrupt_existing_cached_blueprints()
    {
        await factory.SeedHouseholdMemberAsync();

        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "seeded-bp", "1.0.0", name: "Seeded Blueprint",
            contentJson: BuildMinimalWorkflowJson("Seeded Blueprint"));

        factory.BlueprintHttpResponder = (request, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("Simulated network failure"));

        using var setupScope = factory.Services.CreateScope();
        var setupDb = setupScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var repoEntity = await setupDb.BlueprintRepositories.FirstAsync(r => r.Id == repoId);
        repoEntity.UpdateSettings("Resilience Repo", null, null, "https://blueprints.test/raw/{branch}/{path}", null);
        await setupDb.SaveChangesAsync();

        var failedSyncResponse = await client.PostAsync($"/api/blueprints/repositories/{repoId}/sync", null);
        failedSyncResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var reposResponse = await client.GetAsync("/api/blueprints/repositories");
        var repos = await reposResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintRepositoryDto>>();
        repos.Should().Contain(r => r.Id == repoId && r.LastSyncStatus == "Error");

        var listResponse = await client.GetAsync($"/api/blueprints?repoId={repoId}");
        var blueprints = await listResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintSummaryDto>>();
        blueprints.Should().ContainSingle(b => b.BlueprintId == "seeded-bp" && !b.IsTampered);
    }

    [Fact]
    public async Task SyncRepository_manifest_missing_blueprint_id_marks_repo_as_error()
    {
        await factory.SeedHouseholdMemberAsync();
        var brokenManifest = """{"schemaVersion":1,"blueprints":[{"name":"No Id Blueprint","version":"1.0.0","file":"test.json","checksum":"sha256:abc"}]}""";
        factory.BlueprintHttpResponder = (request, _) => Task.FromResult(JsonResponse(brokenManifest));

        var createResponse = await client.PostAsJsonAsync("/api/blueprints/repositories",
            new AddBlueprintRepositoryRequest("Missing Id Repo", "https://custom-git.example/org/missingid",
                "main", "Community", "https://blueprints.test/raw/{branch}/{path}"));
        var created = await createResponse.Content.ReadFromJsonAsync<BlueprintRepositoryDto>();

        var syncResponse = await client.PostAsync($"/api/blueprints/repositories/{created!.Id}/sync", null);
        syncResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);

        var reposResponse = await client.GetAsync("/api/blueprints/repositories");
        var repos = await reposResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintRepositoryDto>>();
        var repo = repos.Should().Contain(r => r.Id == created.Id).Subject;
        repo.LastSyncStatus.Should().Be("Error");
        repo.LastSyncError.Should().Contain("blueprint id is required");
    }

    [Fact]
    public async Task SyncRepository_broken_manifest_does_not_uninstall_existing_blueprint_installations()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "stable-bp", "1.0.0", name: "Stable Blueprint",
            contentJson: BuildMinimalWorkflowJson("Stable Blueprint"));

        var installResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/stable-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null));
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        factory.BlueprintHttpResponder = (request, _) =>
            Task.FromResult(JsonResponse("""{"schemaVersion":99,"blueprints":[]}"""));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var repoEntity = await db.BlueprintRepositories.FirstAsync(r => r.Id == repoId);
        repoEntity.UpdateSettings("Stable Repo with RawUrl", null, null, "https://blueprints.test/raw/{branch}/{path}", null);
        await db.SaveChangesAsync();

        await client.PostAsync($"/api/blueprints/repositories/{repoId}/sync", null);

        var installations = await db.BlueprintInstallations
            .Where(i => i.RepositoryId == repoId && i.BlueprintId == "stable-bp")
            .ToListAsync();
        installations.Should().HaveCount(1);
        installations.First().InstalledVersion.Should().Be("1.0.0");
    }

    [Fact]
    public async Task Provenance_after_update_both_installation_records_are_preserved()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "update-prov-bp", "1.0.0", name: "Update Provenance Blueprint",
            contentJson: BuildMinimalWorkflowJson("Update Provenance Blueprint"));

        var installResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/update-prov-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null));
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var firstInstall = await installResponse.Content.ReadFromJsonAsync<InstallBlueprintResponse>();

        await UpdateCacheEntryVersionAsync(repoId, "update-prov-bp", "2.0.0");

        var updatesResponse = await client.GetAsync("/api/blueprints/updates");
        var updates = await updatesResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<UpdateAvailableDto>>();
        updates.Should().ContainSingle(u => u.BlueprintId == "update-prov-bp" && u.InstalledVersion == "1.0.0" && u.LatestVersion == "2.0.0");

        factory.Clock.UtcNow = factory.Clock.UtcNow.AddSeconds(1);
        var updateInstallResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/update-prov-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, "Update Provenance Blueprint v2", null));
        updateInstallResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var secondInstall = await updateInstallResponse.Content.ReadFromJsonAsync<InstallBlueprintResponse>();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var allInstallations = await db.BlueprintInstallations
            .Where(i => i.RepositoryId == repoId && i.BlueprintId == "update-prov-bp")
            .OrderBy(i => i.InstalledUtc)
            .ToListAsync();
        allInstallations.Should().HaveCount(2, "both the v1.0.0 and v2.0.0 installation records must be retained as provenance");
        allInstallations[0].InstalledVersion.Should().Be("1.0.0");
        allInstallations[1].InstalledVersion.Should().Be("2.0.0");
        allInstallations[0].WorkflowId.Should().Be(firstInstall!.WorkflowId);
        allInstallations[1].WorkflowId.Should().Be(secondInstall!.WorkflowId);

        var listingResponse = await client.GetAsync($"/api/blueprints?repoId={repoId}");
        var listing = await listingResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintSummaryDto>>();
        listing.Should().ContainSingle(b => b.BlueprintId == "update-prov-bp" && b.InstalledVersion == "2.0.0" && !b.UpdateAvailable);

        var deleteV1Response = await client.DeleteAsync($"/api/workflows/{firstInstall!.WorkflowId}");
        deleteV1Response.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "the superseded v1.0.0 workflow still has a provenance record and must be guarded from direct deletion");

        var deleteV2Response = await client.DeleteAsync($"/api/workflows/{secondInstall!.WorkflowId}");
        deleteV2Response.StatusCode.Should().Be(HttpStatusCode.Conflict,
            "the current v2.0.0 workflow also has a provenance record and must be guarded from direct deletion");
    }

    [Fact]
    public async Task DeleteWorkflow_installed_from_blueprint_returns_409()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "delete-guard-bp", "1.0.0", name: "Delete Guard Blueprint",
            contentJson: BuildMinimalWorkflowJson("Delete Guard Blueprint"));

        var installResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/delete-guard-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null));
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var installed = await installResponse.Content.ReadFromJsonAsync<InstallBlueprintResponse>();

        var deleteWorkflowResponse = await client.DeleteAsync($"/api/workflows/{installed!.WorkflowId}");

        deleteWorkflowResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var workflowExists = await db.WorkflowStore().Workflows.AnyAsync(w => w.Id == installed.WorkflowId);
        workflowExists.Should().BeTrue();

        var installations = await db.BlueprintInstallations
            .Where(i => i.WorkflowId == installed.WorkflowId)
            .ToListAsync();
        installations.Should().HaveCount(1);
    }

    [Fact]
    public async Task ListBlueprints_filters_by_trust_level()
    {
        await factory.SeedHouseholdMemberAsync();
        await SeedRepositoryAndCacheEntryAsync("verified-bp", "1.0.0", repoName: "Verified Repo",
            trustLevel: BlueprintTrustLevel.Verified);
        await SeedRepositoryAndCacheEntryAsync("community-bp", "1.0.0", repoName: "Community Repo",
            trustLevel: BlueprintTrustLevel.Community);

        var response = await client.GetAsync("/api/blueprints?trust=Verified");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintSummaryDto>>();
        result.Should().ContainSingle(b => b.BlueprintId == "verified-bp" && b.TrustLevel == "Verified");
        result.Should().NotContain(b => b.BlueprintId == "community-bp");
    }

    [Fact]
    public async Task SyncRepository_malformed_json_body_marks_repo_as_error_and_leaves_existing_installations_intact()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepositoryAndCacheEntryAsync(
            "pre-sync-bp", "1.0.0", name: "Pre-Sync Blueprint",
            contentJson: BuildMinimalWorkflowJson("Pre-Sync Blueprint"));

        var installResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/pre-sync-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null));
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var setupScope = factory.Services.CreateScope();
        var setupDb = setupScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var repoEntity = await setupDb.BlueprintRepositories.FirstAsync(r => r.Id == repoId);
        repoEntity.UpdateSettings("Pre-Sync Repo", null, null, "https://blueprints.test/raw/{branch}/{path}", null);
        await setupDb.SaveChangesAsync();

        factory.BlueprintHttpResponder = (request, _) =>
            Task.FromResult(JsonResponse("{ this is not valid json at all !!!"));

        await client.PostAsync($"/api/blueprints/repositories/{repoId}/sync", null);

        var reposResponse = await client.GetAsync("/api/blueprints/repositories");
        var repos = await reposResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintRepositoryDto>>();
        var repo = repos.Should().Contain(r => r.Id == repoId).Subject;
        repo.LastSyncStatus.Should().Be("Error");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var installations = await db.BlueprintInstallations
            .Where(i => i.RepositoryId == repoId && i.BlueprintId == "pre-sync-bp")
            .ToListAsync();
        installations.Should().HaveCount(1, "malformed JSON sync must not remove existing installation provenance");
    }

    private async Task<(Guid repoId, Guid entryId)> SeedRepositoryAndCacheEntryAsync(
        string blueprintId,
        string version,
        string repoName = "Test Repo",
        string? name = null,
        string[]? tags = null,
        string? contentJson = null,
        bool isTampered = false,
        BlueprintTrustLevel trustLevel = BlueprintTrustLevel.Community)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var repoId = Guid.NewGuid();
        var repo = new BlueprintRepository(
            repoId, repoName, "https://github.com/test/blueprints", "main", "/",
            null, true, trustLevel, TestAuthHandler.UserId, factory.Clock.UtcNow);
        db.BlueprintRepositories.Add(repo);

        var displayName = name ?? blueprintId;
        var effectiveTags = tags ?? [];
        var manifestEntry = new
        {
            id = blueprintId,
            name = displayName,
            version,
            file = $"{blueprintId}.json",
            checksum = "abc123",
            tags = effectiveTags,
            minPlatformVersion = (string?)null,
            author = "Test Author",
            description = $"Description for {displayName}"
        };

        var entryId = Guid.NewGuid();
        var entry = new BlueprintCacheEntry(
            entryId, repoId, blueprintId, version,
            "sha256-abc123",
            isTampered,
            factory.Clock.UtcNow);
        db.BlueprintCacheEntries.Add(entry);

        await db.SaveChangesAsync();

        var objectStorageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
        var cacheStorage = objectStorageProvider.ForCore("blueprint-cache");
        await cacheStorage.PutBytesAsync(entry.ManifestKey,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestEntry)), options: null);
        await cacheStorage.PutBytesAsync(entry.ContentKey,
            Encoding.UTF8.GetBytes(contentJson ?? BuildMinimalWorkflowJson(displayName)), options: null);

        return (repoId, entryId);
    }

    private async Task UpdateCacheEntryVersionAsync(Guid repoId, string blueprintId, string newVersion)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entry = await db.BlueprintCacheEntries
            .FirstAsync(e => e.RepositoryId == repoId && e.BlueprintId == blueprintId);

        var manifestEntry = new
        {
            id = blueprintId,
            name = blueprintId,
            version = newVersion,
            file = $"{blueprintId}.json",
            checksum = "abc123newversion",
            tags = Array.Empty<string>(),
            minPlatformVersion = (string?)null,
            author = "Test Author",
            description = "Updated"
        };

        entry.Update(newVersion, "sha256-updated", false, factory.Clock.UtcNow);

        var objectStorageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
        var cacheStorage = objectStorageProvider.ForCore("blueprint-cache");
        await cacheStorage.PutBytesAsync(entry.ManifestKey,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestEntry)), options: null);

        await db.SaveChangesAsync();
    }

    private static string BuildMinimalWorkflowJson(string name)
    {
        return BuildWorkflowExportJson(name, SeededWorkflow.StartOnly);
    }

    private static string BuildWorkflowJsonWithCSharpNode()
    {
        return BuildWorkflowExportJson(
            "CSharp Workflow",
            """{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","configuration":{},"position":{"x":0,"y":0}},{"id":"node-1","blockTypeId":"CSharpScript","configuration":{"Code":"// installed from a blueprint"},"position":{"x":0,"y":0}}],"edges":[{"id":"e1","sourceNodeId":"start","targetNodeId":"node-1","mappings":{}}]}""");
    }

    private static string BuildWorkflowJsonWithRequiredInput(string blueprintName, string inputName)
    {
        return $$"""
        {
          "schemaVersion": "1.0",
          "exportedAtUtc": "2026-04-28T10:00:00+00:00",
          "name": "{{blueprintName}}",
          "description": null,
          "definitionJson": "{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"}],\"edges\":[]}",
          "inputParametersJson": null,
          "outputParametersJson": null,
          "inputs": [
            {
              "name": "{{inputName}}",
              "label": "Target Device",
              "required": true,
              "selector": { "type": "device" }
            }
          ]
        }
        """;
    }

    private static string BuildWorkflowExportJson(string name, string definitionJson)
    {
        var dto = new WorkflowExportDto("1.0", new DateTimeOffset(2026, 4, 28, 10, 0, 0, TimeSpan.Zero),
            name, null, definitionJson, null, null);
        return JsonSerializer.Serialize(dto);
    }

    private static string BuildManifestJson(params (string Id, string Name, string Version, string File, string Checksum, string[] Tags)[] entries)
    {
        var manifest = new
        {
            schemaVersion = 1,
            blueprints = entries.Select(e => new
            {
                id = e.Id,
                name = e.Name,
                version = e.Version,
                file = e.File,
                checksum = e.Checksum,
                tags = e.Tags,
                minPlatformVersion = (string?)null,
                author = "Integration Tests",
                description = $"Description for {e.Name}"
            })
        };
        return JsonSerializer.Serialize(manifest);
    }

    private static string Sha256(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return "sha256:" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
