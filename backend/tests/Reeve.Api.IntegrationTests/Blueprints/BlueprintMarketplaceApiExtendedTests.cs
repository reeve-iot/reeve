using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;

namespace Reeve.Api.IntegrationTests.Blueprints;

[Collection("IntegrationTests")]
public sealed class BlueprintMarketplaceApiExtendedTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public BlueprintMarketplaceApiExtendedTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.ExcludedPermissions.Clear();
        factory.Clock.Reset();
        factory.BlueprintHttpResponder = null;
    }

    [Fact]
    public async Task AtomicSync_ParseFailureOnSecondBlueprint_LiveCacheUnchanged_And_LastSyncError_Set()
    {
        await factory.SeedHouseholdMemberAsync();

        var (repoId, _) = await SeedRepoWithCacheEntries(
            ("seeded-1", "1.0.0", "Seeded One"),
            ("seeded-2", "1.0.0", "Seeded Two"),
            ("seeded-3", "1.0.0", "Seeded Three"));

        var content1 = BuildWorkflowJson("Blueprint One");
        var content2Bad = """{"not":"valid-workflow-export"}""";
        var content3 = BuildWorkflowJson("Blueprint Three");

        factory.BlueprintHttpResponder = (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            return Task.FromResult(path switch
            {
                "/raw/main/reeve-blueprints.json" => JsonResponse(BuildManifest(
                    ("bp-1", "Blueprint One", "2.0.0", "bp-1.json", Sha256(content1)),
                    ("bp-2", "Blueprint Two", "2.0.0", "bp-2.json", Sha256(content2Bad)),
                    ("bp-3", "Blueprint Three", "2.0.0", "bp-3.json", Sha256(content3)))),
                "/raw/main/bp-1.json" => JsonResponse(content1),
                "/raw/main/bp-2.json" => JsonResponse(content2Bad),
                "/raw/main/bp-3.json" => JsonResponse(content3),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = req },
            });
        };

        var syncResp = await client.PostAsync($"/api/blueprints/repositories/{repoId}/sync", null);
        syncResp.StatusCode.Should().Be(HttpStatusCode.Accepted);

        await WaitForSyncAsync(repoId, expectError: true, timeoutSeconds: 15);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var liveEntries = await db.BlueprintCacheEntries
            .Where(e => e.RepositoryId == repoId)
            .ToListAsync();

        liveEntries.Should().HaveCount(3, "atomic sync failure must leave the 3 original cache entries intact");
        liveEntries.Select(e => e.BlueprintId)
            .Should().BeEquivalentTo(["seeded-1", "seeded-2", "seeded-3"],
                "none of the new blueprint IDs should have replaced the originals");

        var repo = await db.BlueprintRepositories.FirstAsync(r => r.Id == repoId);
        repo.LastSyncError.Should().NotBeNullOrWhiteSpace("parse failure must record an error message");
        repo.LastSyncStatus.Should().Be(BlueprintSyncStatus.Error);
    }

    [Fact]
    public async Task Install_Returns_403_When_BlueprintsInstall_Missing()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.BlueprintsInstall);

        var repoId = Guid.NewGuid();
        var installReq = new InstallBlueprintWithInputsRequest(Version: "1.0.0", InputBindings: null, NewName: null, FolderId: null);
        var response = await client.PostAsJsonAsync(
            $"/api/blueprints/marketplace/{repoId}/test-bp/install",
            installReq);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "install endpoint must gate on blueprints.install and return 403, not 401");
    }

    [Fact]
    public async Task Rollback_Returns_403_When_BlueprintsInstall_Missing()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.BlueprintsInstall);

        var repoId = Guid.NewGuid();
        var rollbackReq = new BlueprintRollbackRequest(Version: "1.0.0");
        var response = await client.PostAsJsonAsync(
            $"/api/blueprints/marketplace/{repoId}/test-bp/rollback",
            rollbackReq);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "rollback endpoint must gate on blueprints.install and return 403, not 401");
    }

    [Fact]
    public async Task Rollback_without_an_installation_id_answers_409_when_the_blueprint_is_installed_twice()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepoWithCacheEntries(("twice-bp", "1.0.0", "Twice Blueprint"));
        foreach (var name in new[] { "First room", "Second room" })
        {
            var installed = await client.PostAsJsonAsync(
                $"/api/blueprints/{repoId}/twice-bp/install-with-inputs",
                new InstallBlueprintWithInputsRequest("1.0.0", null, name, null));
            installed.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var response = await client.PostAsJsonAsync(
            $"/api/blueprints/marketplace/{repoId}/twice-bp/rollback",
            new BlueprintRollbackRequest("1.0.0"));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("installationId");
    }

    [Fact]
    public async Task Rollback_answers_409_describing_the_missing_input_and_succeeds_once_it_is_sent()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepoWithCacheEntries(("needs-bp", "1.0.0", "Needs Blueprint"));
        var installed = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/needs-bp/install-with-inputs",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null));
        installed.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = JsonSerializer.Serialize(new
        {
            schemaVersion = "1",
            exportedAtUtc = "2026-05-01T00:00:00+00:00",
            name = "Needs Blueprint",
            description = (string?)null,
            definitionJson = SeededWorkflow.OneBlock,
            inputs = new object[]
            {
                new { name = "pause", label = "Pause", required = false, selector = new { type = "number" } },
                new { name = "delay", label = "Delay", required = true, selector = new { type = "number" } },
            },
        });
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var stored = new BlueprintInstall(
                Guid.NewGuid(), repoId, "needs-bp", "0.5.0", factory.Clock.UtcNow, TestAuthHandler.UserId);
            db.BlueprintInstalls.Add(stored);
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore("blueprint-marketplace")
                .PutBytesAsync(
                    stored.ObjectStorageKey,
                    JsonSerializer.SerializeToUtf8Bytes(new { ContentSnapshotJson = content, InputBindingsJson = "{}" }),
                    options: null);
        }

        var url = $"/api/blueprints/marketplace/{repoId}/needs-bp/rollback";
        var refused = await client.PostAsJsonAsync(url, new BlueprintRollbackRequest("0.5.0"));

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var problem = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("errorCode").GetString().Should().Be("rollback_inputs_required");
        using var inputs = JsonDocument.Parse(problem.RootElement.GetProperty("inputsSchemaJson").GetString()!);
        inputs.RootElement.EnumerateArray().Select(i => i.GetProperty("name").GetString())
            .Should().Equal("delay");

        var accepted = await client.PostAsJsonAsync(url, new BlueprintRollbackRequest(
            "0.5.0", InputBindings: new Dictionary<string, object?> { ["delay"] = 5 }));

        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await accepted.Content.ReadFromJsonAsync<BlueprintRollbackResponse>())!.ToVersion.Should().Be("0.5.0");
    }

    [Fact]
    public async Task Rollback_Returns_400_When_ContentSnapshot_Missing_Or_Corrupt()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepoWithCacheEntries(("gone-bp", "1.0.0", "Gone Blueprint"));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.BlueprintInstalls.Add(new BlueprintInstall(
                Guid.NewGuid(), repoId, "gone-bp", "1.0.0",
                factory.Clock.UtcNow, TestAuthHandler.UserId));
            var workflow = new Workflow(
                Guid.NewGuid(), "Gone Blueprint", null, TestAuthHandler.UserId, factory.Clock.UtcNow, null, null, null);
            db.WorkflowStore().Workflows.Add(workflow);
            await db.WorkflowStore().SaveChangesAsync();
            db.BlueprintInstallations.Add(new BlueprintInstallation(
                Guid.NewGuid(), workflow.Id, repoId, "gone-bp", "1.0.0", null,
                factory.Clock.UtcNow, TestAuthHandler.UserId));
            await db.SaveChangesAsync();
        }

        var rollbackReq = new BlueprintRollbackRequest("1.0.0");
        var response = await client.PostAsJsonAsync(
            $"/api/blueprints/marketplace/{repoId}/gone-bp/rollback",
            rollbackReq);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a rollback whose recorded content snapshot is missing/corrupt must fail loud as a clean 400, " +
            "not a 500 unhandled server error");
    }

    [Fact]
    public async Task GetMarketplace_Returns_403_When_BlueprintsInstall_Missing()
    {
        await factory.SeedHouseholdMemberAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.BlueprintsInstall);

        var response = await client.GetAsync("/api/blueprints/marketplace");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ListMarketplace_HasRecentUpdatesFilter_ReturnsBlueprintsWithinWindow()
    {
        await factory.SeedHouseholdMemberAsync();

        var now = factory.Clock.UtcNow;
        var repoId = Guid.NewGuid();

        await SeedRepoDirectAsync(repoId);
        await SeedCacheEntryDirectAsync(repoId, "recent-bp", "Recent Blueprint", now.AddDays(-5));
        await SeedCacheEntryDirectAsync(repoId, "old-bp", "Old Blueprint", now.AddDays(-45));

        var recentResponse = await client.GetAsync("/api/blueprints/marketplace?hasRecentUpdates=true");
        recentResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var recentResult = await recentResponse.Content.ReadFromJsonAsync<BlueprintMarketplaceListDto>();
        recentResult!.Items.Should().Contain(i => i.BlueprintSlug == "recent-bp");
        recentResult.Items.Should().NotContain(i => i.BlueprintSlug == "old-bp");

        var allResponse = await client.GetAsync("/api/blueprints/marketplace?hasRecentUpdates=false");
        allResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var allResult = await allResponse.Content.ReadFromJsonAsync<BlueprintMarketplaceListDto>();
        allResult!.Items.Should().Contain(i => i.BlueprintSlug == "recent-bp");
        allResult.Items.Should().Contain(i => i.BlueprintSlug == "old-bp");
    }

    [Fact]
    public async Task Browsing_the_marketplace_writes_no_audit_row()
    {
        var browsingUserId = Guid.NewGuid();
        TestAuthHandler.UserId = browsingUserId;
        await factory.SeedHouseholdMemberAsync();

        for (var i = 0; i < 3; i++)
        {
            var resp = await client.GetAsync("/api/blueprints/marketplace");
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.AuditEntries.CountAsync(e => e.UserId == browsingUserId)).Should().Be(0);
    }

    [PerformanceFact]
    [Trait("Category", "perf")]
    public async Task ListMarketplace_500CachedBlueprints_RespondsUnder200ms()
    {
        await factory.SeedHouseholdMemberAsync();

        var repoId = Guid.NewGuid();
        await SeedRepoDirectAsync(repoId);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var objectStorageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
            var cacheStorage = objectStorageProvider.ForCore("blueprint-cache");
            var minimalContent = Encoding.UTF8.GetBytes(
                """{"schemaVersion":"1","exportedAtUtc":"2026-05-01T00:00:00+00:00","name":"x","description":null,"definitionJson":"{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"}],\"edges\":[]}"}""");

            for (var i = 0; i < 500; i++)
            {
                var slug = $"perf-bp-{i:D4}";
                var manifest = new
                {
                    id = slug,
                    name = $"Perf Blueprint {i:D4}",
                    version = "1.0.0",
                    file = $"{slug}.json",
                    checksum = "sha256-perf",
                    tags = Array.Empty<string>(),
                    author = "Perf Test",
                    description = "Generated for perf benchmark.",
                };
                var entry = new BlueprintCacheEntry(
                    Guid.NewGuid(), repoId, slug, "1.0.0",
                    "sha256-perf",
                    false,
                    factory.Clock.UtcNow);
                db.BlueprintCacheEntries.Add(entry);
                await cacheStorage.PutBytesAsync(entry.ManifestKey,
                    Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest)), options: null);
                await cacheStorage.PutBytesAsync(entry.ContentKey, minimalContent, options: null);
            }
            await db.SaveChangesAsync();
        }

        await client.GetAsync("/api/blueprints/marketplace?pageSize=1");

        var sw = Stopwatch.StartNew();
        var response = await client.GetAsync("/api/blueprints/marketplace?pageSize=30");
        sw.Stop();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<BlueprintMarketplaceListDto>();
        result!.TotalCount.Should().Be(500);

        sw.ElapsedMilliseconds.Should().BeLessThan(200,
            $"GET /marketplace for 500 blueprints must complete in <200ms; took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task GetDetail_InstallCount_ExcludesSoftDeletedRows()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepoWithCacheEntries(("count-bp", "1.0.0", "Count Blueprint"));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            for (var i = 0; i < 3; i++)
                db.BlueprintInstalls.Add(new BlueprintInstall(Guid.NewGuid(), repoId, "count-bp", $"1.{i}.0",
                    factory.Clock.UtcNow, TestAuthHandler.UserId));
            for (var i = 0; i < 2; i++)
            {
                var deleted = new BlueprintInstall(Guid.NewGuid(), repoId, "count-bp", $"0.{i}.0",
                    factory.Clock.UtcNow.AddDays(-10), TestAuthHandler.UserId);
                deleted.SoftDelete(factory.Clock.UtcNow);
                db.BlueprintInstalls.Add(deleted);
            }
            await db.SaveChangesAsync();
        }

        var response = await client.GetAsync($"/api/blueprints/marketplace/{repoId}/count-bp");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await response.Content.ReadFromJsonAsync<BlueprintMarketplaceDetailDto>();
        detail!.InstallCount.Should().Be(3,
            "soft-deleted BlueprintInstall rows must not be counted");
    }

    [Fact]
    public async Task EndToEnd_Install_Then_Rollback_Audits()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedRepoWithCacheEntries(("e2e-bp", "1.0.0", "E2E Blueprint"));

        var installReq = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        var installResp = await client.PostAsJsonAsync(
            $"/api/blueprints/marketplace/{repoId}/e2e-bp/install",
            installReq);
        installResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var detailResp = await client.GetAsync($"/api/blueprints/marketplace/{repoId}/e2e-bp");
        var detail = await detailResp.Content.ReadFromJsonAsync<BlueprintMarketplaceDetailDto>();
        detail!.InstallCount.Should().Be(1);

        var rollbackReq = new BlueprintRollbackRequest("1.0.0");
        var rollbackResp = await client.PostAsJsonAsync(
            $"/api/blueprints/marketplace/{repoId}/e2e-bp/rollback",
            rollbackReq);
        rollbackResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var rollbackResult = await rollbackResp.Content.ReadFromJsonAsync<BlueprintRollbackResponse>();
        rollbackResult!.ToVersion.Should().Be("1.0.0");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var rolledBackAudit = await db.AuditEntries
            .FirstOrDefaultAsync(e => e.EventType == "blueprint.rolled_back");
        rolledBackAudit.Should().NotBeNull("rollback must emit blueprint.rolled_back audit event");
    }

    [Fact]
    public async Task GetDetail_SourceDeepLink_GitHubRepo_PointsToCorrectBlobUrl()
    {
        await factory.SeedHouseholdMemberAsync();

        var repoId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var repo = new BlueprintRepository(
                repoId, "GitHub Repo",
                "https://github.com/myorg/myrepo", "main", "/",
                null, true, BlueprintTrustLevel.Community,
                TestAuthHandler.UserId, factory.Clock.UtcNow);
            repo.MarkSyncSuccess("abc1234");
            db.BlueprintRepositories.Add(repo);

            var manifestObj = new
            {
                id = "gh-bp",
                name = "GitHub Blueprint",
                version = "1.0.0",
                file = "blueprints/gh-bp.json",
                checksum = "abc",
                tags = Array.Empty<string>(),
                author = "Test",
                description = "GitHub deep-link test"
            };
            var ghEntry = new BlueprintCacheEntry(
                Guid.NewGuid(), repoId, "gh-bp", "1.0.0",
                "sha256-abc",
                false,
                factory.Clock.UtcNow);
            db.BlueprintCacheEntries.Add(ghEntry);
            await db.SaveChangesAsync();

            var objectStorageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
            var cacheStorage = objectStorageProvider.ForCore("blueprint-cache");
            await cacheStorage.PutBytesAsync(ghEntry.ManifestKey,
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestObj)), options: null);
            await cacheStorage.PutBytesAsync(ghEntry.ContentKey,
                Encoding.UTF8.GetBytes("""{"schemaVersion":"1","exportedAtUtc":"2026-05-01T00:00:00+00:00","name":"x","description":null,"definitionJson":"{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"}],\"edges\":[]}"}"""),
                options: null);
        }

        var response = await client.GetAsync($"/api/blueprints/marketplace/{repoId}/gh-bp");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await response.Content.ReadFromJsonAsync<BlueprintMarketplaceDetailDto>();
        detail!.SourceDeepLinkUrl.Should().Be(
            "https://github.com/myorg/myrepo/blob/abc1234/blueprints/gh-bp.json",
            "GitHub deep-link must use the commit SHA");
    }

    [Fact]
    public async Task GetDetail_SourceDeepLink_GitLabRepo_PointsToCorrectBlobUrl()
    {
        await factory.SeedHouseholdMemberAsync();

        var repoId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var repo = new BlueprintRepository(
                repoId, "GitLab Repo",
                "https://gitlab.com/myorg/myrepo", "main", "/",
                null, true, BlueprintTrustLevel.Community,
                TestAuthHandler.UserId, factory.Clock.UtcNow);
            repo.MarkSyncSuccess("feedcafe");
            db.BlueprintRepositories.Add(repo);

            var manifestObj = new
            {
                id = "gl-bp",
                name = "GitLab Blueprint",
                version = "1.0.0",
                file = "blueprints/gl-bp.json",
                checksum = "abc",
                tags = Array.Empty<string>(),
                author = "Test",
                description = "GitLab deep-link test"
            };
            var glEntry = new BlueprintCacheEntry(
                Guid.NewGuid(), repoId, "gl-bp", "1.0.0",
                "sha256-abc",
                false,
                factory.Clock.UtcNow);
            db.BlueprintCacheEntries.Add(glEntry);
            await db.SaveChangesAsync();

            var objectStorageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
            var cacheStorage = objectStorageProvider.ForCore("blueprint-cache");
            await cacheStorage.PutBytesAsync(glEntry.ManifestKey,
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestObj)), options: null);
            await cacheStorage.PutBytesAsync(glEntry.ContentKey,
                Encoding.UTF8.GetBytes("""{"schemaVersion":"1","exportedAtUtc":"2026-05-01T00:00:00+00:00","name":"x","description":null,"definitionJson":"{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"}],\"edges\":[]}"}"""),
                options: null);
        }

        var response = await client.GetAsync($"/api/blueprints/marketplace/{repoId}/gl-bp");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await response.Content.ReadFromJsonAsync<BlueprintMarketplaceDetailDto>();
        detail!.SourceDeepLinkUrl.Should().Be(
            "https://gitlab.com/myorg/myrepo/-/blob/feedcafe/blueprints/gl-bp.json",
            "GitLab deep-link must use /-/blob/{ref}/{path} format");
    }

    private async Task SeedRepoDirectAsync(Guid repoId, string url = "https://github.com/owner/repo")
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.BlueprintRepositories.Add(new BlueprintRepository(
            repoId, $"Repo-{repoId:N}", url, "main", "/",
            null, true, BlueprintTrustLevel.Community,
            TestAuthHandler.UserId, factory.Clock.UtcNow));
        await db.SaveChangesAsync();
    }

    private async Task SeedCacheEntryDirectAsync(Guid repoId, string slug, string name, DateTimeOffset fetchedUtc)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var manifestObj = new
        {
            id = slug, name, version = "1.0.0",
            file = $"{slug}.json", checksum = "abc123",
            tags = Array.Empty<string>(), author = "Test",
            description = $"Description for {name}"
        };
        var entry = new BlueprintCacheEntry(
            Guid.NewGuid(), repoId, slug, "1.0.0",
            "sha256-abc123", false, fetchedUtc);
        db.BlueprintCacheEntries.Add(entry);
        await db.SaveChangesAsync();

        var objectStorageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
        var cacheStorage = objectStorageProvider.ForCore("blueprint-cache");
        await cacheStorage.PutBytesAsync(entry.ManifestKey,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestObj)), options: null);
        await cacheStorage.PutBytesAsync(entry.ContentKey,
            Encoding.UTF8.GetBytes("""{"schemaVersion":"1","exportedAtUtc":"2026-05-01T00:00:00+00:00","name":"x","description":null,"definitionJson":"{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"}],\"edges\":[]}"}"""),
            options: null);
    }

    private async Task<(Guid repoId, Guid entryId)> SeedRepoWithCacheEntries(
        params (string Slug, string Version, string Name)[] blueprints)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var objectStorageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
        var cacheStorage = objectStorageProvider.ForCore("blueprint-cache");

        var repoId = Guid.NewGuid();
        db.BlueprintRepositories.Add(new BlueprintRepository(
            repoId, $"Repo-{repoId:N}", "https://github.com/owner/repo", "main", "/",
            null, true, BlueprintTrustLevel.Community,
            TestAuthHandler.UserId, factory.Clock.UtcNow));

        var firstEntryId = Guid.Empty;
        foreach (var (slug, version, name) in blueprints)
        {
            var manifestObj = new
            {
                id = slug, name, version,
                file = $"{slug}.json", checksum = "sha256-abc123",
                tags = Array.Empty<string>(), author = "Test Author",
                description = $"Description for {name}",
            };
            var entryId = Guid.NewGuid();
            if (firstEntryId == Guid.Empty) firstEntryId = entryId;
            var entry = new BlueprintCacheEntry(
                entryId, repoId, slug, version,
                "sha256-abc123",
                false,
                factory.Clock.UtcNow);
            db.BlueprintCacheEntries.Add(entry);
            await cacheStorage.PutBytesAsync(entry.ManifestKey,
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestObj)), options: null);
            await cacheStorage.PutBytesAsync(entry.ContentKey,
                Encoding.UTF8.GetBytes(BuildWorkflowJson(name)), options: null);
        }

        await db.SaveChangesAsync();
        return (repoId, firstEntryId);
    }

    private async Task WaitForSyncAsync(Guid repoId, bool expectError, int timeoutSeconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var repo = await db.BlueprintRepositories.FirstOrDefaultAsync(r => r.Id == repoId);
            if (repo is null) break;
            if (expectError && repo.LastSyncStatus == BlueprintSyncStatus.Error)
                return;
            if (!expectError && repo.LastSyncStatus == BlueprintSyncStatus.Success)
                return;
            await Task.Delay(200);
        }
    }

    private static string BuildWorkflowJson(string name)
    {
        return JsonSerializer.Serialize(new
        {
            schemaVersion = "1",
            exportedAtUtc = "2026-05-01T00:00:00+00:00",
            name,
            description = (string?)null,
            definitionJson = SeededWorkflow.OneBlock,
        });
    }

    private static string BuildManifest(params (string Id, string Name, string Version, string File, string Checksum)[] entries)
    {
        return JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            blueprints = entries.Select(e => new
            {
                id = e.Id, name = e.Name, version = e.Version,
                file = e.File, checksum = e.Checksum,
                tags = Array.Empty<string>(),
                minPlatformVersion = (string?)null,
                author = "Test",
                description = $"Description for {e.Name}",
            }),
        });
    }

    private static string Sha256(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return "sha256:" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
