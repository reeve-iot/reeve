using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class BlueprintMarketplaceApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public BlueprintMarketplaceApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
    }

    [Fact]
    public async Task ListMarketplace_returns_200_with_seeded_blueprint()
    {
        await factory.SeedHouseholdMemberAsync();
        await SeedCacheEntryAsync("motion-lights", "1.0.0", "Motion Lights", repoName: "Official");

        var response = await client.GetAsync("/api/blueprints/marketplace");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<BlueprintMarketplaceListDto>();
        result.Should().NotBeNull();
        result!.Items.Should().ContainSingle(i => i.Name == "Motion Lights");
    }

    [Fact]
    public async Task ListMarketplace_returns_empty_when_no_blueprints()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/blueprints/marketplace");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<BlueprintMarketplaceListDto>();
        result!.Items.Should().BeEmpty();
        result.TotalCount.Should().Be(0);
    }

    [Fact]
    public async Task ListMarketplace_filters_by_search_term()
    {
        await factory.SeedHouseholdMemberAsync();
        await SeedCacheEntryAsync("motion-lights", "1.0.0", "Motion Lights");
        await SeedCacheEntryAsync("temp-alert", "1.0.0", "Temperature Alert");

        var response = await client.GetAsync("/api/blueprints/marketplace?search=motion");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<BlueprintMarketplaceListDto>();
        result!.Items.Should().ContainSingle(i => i.Name == "Motion Lights");
        result.Items.Should().NotContain(i => i.Name == "Temperature Alert");
    }

    [Fact]
    public async Task GetDetail_returns_200_for_existing_blueprint()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedCacheEntryAsync("motion-lights", "1.0.0", "Motion Lights");

        var response = await client.GetAsync($"/api/blueprints/marketplace/{repoId}/motion-lights");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await response.Content.ReadFromJsonAsync<BlueprintMarketplaceDetailDto>();
        detail.Should().NotBeNull();
        detail!.Name.Should().Be("Motion Lights");
        detail.BlueprintSlug.Should().Be("motion-lights");
    }

    [Fact]
    public async Task GetDetail_returns_404_for_unknown_blueprint()
    {
        await factory.SeedHouseholdMemberAsync();
        var repoId = Guid.NewGuid();

        var response = await client.GetAsync($"/api/blueprints/marketplace/{repoId}/nonexistent");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetVersions_returns_200_with_empty_list_when_never_installed()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedCacheEntryAsync("motion-lights", "1.0.0", "Motion Lights");

        var response = await client.GetAsync($"/api/blueprints/marketplace/{repoId}/motion-lights/versions");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var versions = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<BlueprintVersionDto>>();
        versions.Should().ContainSingle(v => v.Version == "1.0.0" && v.IsCurrentCached);
    }

    [Fact]
    public async Task GetInstalled_returns_200_with_empty_list_when_nothing_installed()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.GetAsync("/api/blueprints/installed");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<InstalledBlueprintDto>>();
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetInstalled_returns_installed_blueprints_after_install()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedCacheEntryAsync("motion-lights", "1.0.0", "Motion Lights",
            contentJson: BuildMinimalWorkflowJson("Motion Lights"));

        var installReq = new InstallBlueprintWithInputsRequest(Version: "1.0.0", InputBindings: null, NewName: null, FolderId: null);
        var installResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/marketplace/{repoId}/motion-lights/install",
            installReq);
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var installedResponse = await client.GetAsync("/api/blueprints/installed");
        installedResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var installed = await installedResponse.Content.ReadFromJsonAsync<IReadOnlyCollection<InstalledBlueprintDto>>();
        installed.Should().ContainSingle(b => b.BlueprintSlug == "motion-lights");
    }

    [Fact]
    public async Task Install_creates_BlueprintInstall_row_in_database()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedCacheEntryAsync("temp-alert", "2.0.0", "Temperature Alert",
            contentJson: BuildMinimalWorkflowJson("Temperature Alert"));

        var installReq = new InstallBlueprintWithInputsRequest(Version: "2.0.0", InputBindings: null, NewName: null, FolderId: null);
        var installResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/marketplace/{repoId}/temp-alert/install",
            installReq);
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var installRow = await db.BlueprintInstalls
            .FirstOrDefaultAsync(i => i.RepositoryId == repoId && i.BlueprintSlug == "temp-alert");

        installRow.Should().NotBeNull();
        installRow!.Version.Should().Be("2.0.0");
        installRow.IsDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task Install_with_device_binding_does_not_flag_import_warnings()
    {
        await factory.SeedHouseholdMemberAsync();
        var deviceId = await factory.CreateControllableDeviceAsync();

        var (repoId, _) = await SeedCacheEntryAsync("device-toggle", "1.0.0", "Device Toggle",
            contentJson: BuildDeviceInputWorkflowJson("Device Toggle"));

        var installReq = new InstallBlueprintWithInputsRequest(
            Version: "1.0.0",
            InputBindings: new Dictionary<string, object?> { ["device"] = deviceId.ToString("D") },
            NewName: null,
            FolderId: null);

        var installResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/marketplace/{repoId}/device-toggle/install", installReq);
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var workflow = await db.WorkflowStore().Workflows.OrderByDescending(w => w.CreatedAtUtc).FirstAsync();

        workflow.HasImportWarnings.Should().BeFalse(
            "the bound device is a LOCAL id the user picked on this instance — there is nothing to " +
            "remap, and a workflow flagged with import warnings can never be executed");
        workflow.ImportWarningsJson.Should().BeNull();
    }

    [Fact]
    public async Task Uninstall_removes_the_install_and_frees_the_workflow_for_deletion()
    {
        await factory.SeedHouseholdMemberAsync();
        var deviceId = await factory.CreateControllableDeviceAsync();
        var (repoId, _) = await SeedCacheEntryAsync("device-toggle", "1.0.0", "Device Toggle",
            contentJson: BuildDeviceInputWorkflowJson("Device Toggle"));

        var installReq = new InstallBlueprintWithInputsRequest(
            Version: "1.0.0",
            InputBindings: new Dictionary<string, object?> { ["device"] = deviceId.ToString("D") },
            NewName: null, FolderId: null);
        var installResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/marketplace/{repoId}/device-toggle/install", installReq);
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        Guid workflowId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            workflowId = (await db.WorkflowStore().Workflows.OrderByDescending(w => w.CreatedAtUtc).FirstAsync()).Id;
        }
        (await client.DeleteAsync($"/api/workflows/{workflowId}")).StatusCode
            .Should().Be(HttpStatusCode.Conflict, "the blueprint provenance row blocks the delete");

        var uninstall = await client.DeleteAsync($"/api/blueprints/installed/{repoId}/device-toggle");
        uninstall.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await uninstall.Content.ReadFromJsonAsync<BlueprintUninstallResponse>();
        result!.InstallsRemoved.Should().Be(1);
        result.RetainedWorkflowIds.Should().Contain(workflowId);

        (await client.GetFromJsonAsync<IReadOnlyCollection<InstalledBlueprintDto>>("/api/blueprints/installed"))
            .Should().BeEmpty("the uninstalled blueprint must disappear from the installed list");

        (await client.DeleteAsync($"/api/workflows/{workflowId}")).StatusCode
            .Should().BeOneOf(HttpStatusCode.NoContent, HttpStatusCode.OK);
    }

    [Fact]
    public async Task Uninstall_with_deleteWorkflow_also_deletes_the_generated_workflow()
    {
        await factory.SeedHouseholdMemberAsync();
        var deviceId = await factory.CreateControllableDeviceAsync();
        var (repoId, _) = await SeedCacheEntryAsync("device-toggle-2", "1.0.0", "Device Toggle 2",
            contentJson: BuildDeviceInputWorkflowJson("Device Toggle 2"));

        var installReq = new InstallBlueprintWithInputsRequest(
            Version: "1.0.0",
            InputBindings: new Dictionary<string, object?> { ["device"] = deviceId.ToString("D") },
            NewName: null, FolderId: null);
        (await client.PostAsJsonAsync($"/api/blueprints/marketplace/{repoId}/device-toggle-2/install", installReq))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        Guid workflowId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            workflowId = (await db.WorkflowStore().Workflows.OrderByDescending(w => w.CreatedAtUtc).FirstAsync()).Id;
        }

        var uninstall = await client.DeleteAsync(
            $"/api/blueprints/installed/{repoId}/device-toggle-2?deleteWorkflow=true");
        uninstall.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await uninstall.Content.ReadFromJsonAsync<BlueprintUninstallResponse>();
        result!.DeletedWorkflowIds.Should().Contain(workflowId);

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await verifyDb.WorkflowStore().Workflows.AnyAsync(w => w.Id == workflowId))
            .Should().BeFalse("deleteWorkflow=true must remove the generated workflow");
    }

    [Fact]
    public async Task Install_with_an_accepted_default_writes_the_default_with_its_json_type()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedCacheEntryAsync("defaulted", "1.0.0", "Defaulted",
            contentJson: BuildDefaultedInputsWorkflowJson("Defaulted"));

        var installReq = new InstallBlueprintWithInputsRequest(
            Version: "1.0.0",
            InputBindings: null,
            NewName: null, FolderId: null);
        var installResponse = await client.PostAsJsonAsync($"/api/blueprints/marketplace/{repoId}/defaulted/install", installReq);
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK, await installResponse.Content.ReadAsStringAsync());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var workflow = await db.WorkflowStore().Workflows.AsNoTracking().SingleAsync(w => w.Name == "Defaulted");
        var definition = (await db.WorkflowStore().WorkflowVersions.AsNoTracking()
            .Where(v => v.WorkflowId == workflow.Id).OrderByDescending(v => v.VersionNumber).FirstAsync()).DefinitionJson;

        definition.Should().NotContain("{{input.");
        var nodes = JsonDocument.Parse(definition).RootElement.GetProperty("nodes").EnumerateArray().ToList();
        var gate = nodes.Single(n => n.GetProperty("id").GetString() == "gate").GetProperty("configuration");
        var wait = nodes.Single(n => n.GetProperty("id").GetString() == "wait").GetProperty("configuration");
        gate.GetProperty("Condition").ValueKind.Should().Be(JsonValueKind.True);
        wait.GetProperty("DurationMs").ValueKind.Should().Be(JsonValueKind.Number);
        wait.GetProperty("DurationMs").GetDouble().Should().Be(7);

        var installation = await db.BlueprintInstallations.AsNoTracking().SingleAsync(i => i.WorkflowId == workflow.Id);
        var stored = JsonDocument.Parse(installation.InputBindingsJson).RootElement;
        stored.GetProperty("armed").ValueKind.Should().Be(JsonValueKind.True);
        stored.GetProperty("level").GetDouble().Should().Be(7);
        stored.GetProperty("window").GetProperty("start").GetString().Should().Be("08:00");
        stored.GetProperty("window").GetProperty("end").GetString().Should().Be("09:00");

        var update = await client.PostAsync($"/api/blueprint-installations/{installation.Id}/update", null);
        update.StatusCode.Should().Be(HttpStatusCode.OK, await update.Content.ReadAsStringAsync());

        var repair = await client.PostAsJsonAsync($"/api/blueprint-installations/{installation.Id}/repair",
            new RepairInstallationRequest(new Dictionary<string, object?> { ["level"] = null }));
        repair.StatusCode.Should().Be(HttpStatusCode.OK, await repair.Content.ReadAsStringAsync());

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var repaired = await verifyDb.BlueprintInstallations.AsNoTracking().SingleAsync(i => i.Id == installation.Id);
        var repairedBindings = JsonDocument.Parse(repaired.InputBindingsJson).RootElement;
        repairedBindings.GetProperty("armed").ValueKind.Should().Be(JsonValueKind.True, "repair merges the declared defaults for unbound inputs");
        repairedBindings.GetProperty("level").GetDouble().Should().Be(7, "an explicit null counts as unbound");
        repairedBindings.GetProperty("window").GetProperty("start").GetString().Should().Be("08:00");
    }

    [Fact]
    public async Task Update_of_an_installation_with_accepted_defaults_keeps_the_stored_default_values()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, entryId) = await SeedCacheEntryAsync("defaulted-upd", "1.0.0", "Defaulted Update",
            contentJson: BuildDefaultedInputsWorkflowJson("Defaulted Update"));
        (await client.PostAsJsonAsync($"/api/blueprints/marketplace/{repoId}/defaulted-upd/install",
            new InstallBlueprintWithInputsRequest("1.0.0", null, null, null))).StatusCode.Should().Be(HttpStatusCode.OK);

        Guid installationId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            installationId = (await db.BlueprintInstallations.AsNoTracking().SingleAsync()).Id;
            var entry = await db.BlueprintCacheEntries.SingleAsync(e => e.Id == entryId);
            entry.Update("2.0.0", "sha256-v2", isTampered: false, factory.Clock.UtcNow);
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore("blueprint-cache")
                .PutBytesAsync(entry.ContentKey,
                    Encoding.UTF8.GetBytes(BuildDefaultedInputsWorkflowJson("Defaulted Update", levelDefault: 9)), options: null);
        }

        var update = await client.PostAsync($"/api/blueprint-installations/{installationId}/update", null);
        update.StatusCode.Should().Be(HttpStatusCode.OK, await update.Content.ReadAsStringAsync());

        using var verifyScope = factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var installation = await verifyDb.BlueprintInstallations.AsNoTracking().SingleAsync(i => i.Id == installationId);
        installation.InstalledVersion.Should().Be("2.0.0");
        var stored = JsonDocument.Parse(installation.InputBindingsJson).RootElement;
        stored.GetProperty("level").GetDouble().Should().Be(7, "the default accepted at install stays with the installation");
        stored.GetProperty("armed").ValueKind.Should().Be(JsonValueKind.True);
        stored.GetProperty("window").GetProperty("end").GetString().Should().Be("09:00");

        var workflow = await verifyDb.WorkflowStore().Workflows.AsNoTracking().SingleAsync(w => w.Id == installation.WorkflowId);
        var definition = (await verifyDb.WorkflowStore().WorkflowVersions.AsNoTracking()
            .Where(v => v.WorkflowId == workflow.Id).OrderByDescending(v => v.VersionNumber).FirstAsync()).DefinitionJson;
        definition.Should().NotContain("{{input.");
        var nodes = JsonDocument.Parse(definition).RootElement.GetProperty("nodes").EnumerateArray().ToList();
        nodes.Single(n => n.GetProperty("id").GetString() == "gate").GetProperty("configuration")
            .GetProperty("Condition").ValueKind.Should().Be(JsonValueKind.True);
        nodes.Single(n => n.GetProperty("id").GetString() == "wait").GetProperty("configuration")
            .GetProperty("DurationMs").GetDouble().Should().Be(7);
    }

    private static string BuildDefaultedInputsWorkflowJson(string name, int levelDefault = 7)
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 0, y = 0 }, configuration = new { } },
                new { id = "gate", blockTypeId = "IfElse", position = new { x = 100, y = 0 }, configuration = new Dictionary<string, object> { ["Condition"] = "{{input.armed}}" } },
                new { id = "wait", blockTypeId = "WaitForDuration", position = new { x = 200, y = 0 }, configuration = new Dictionary<string, object> { ["DurationMs"] = "{{input.level}}" } },
            },
            edges = new object[]
            {
                new { id = "start->gate", sourceNodeId = "start", targetNodeId = "gate", mappings = Array.Empty<object>() },
                new { id = "start->wait", sourceNodeId = "start", targetNodeId = "wait", mappings = Array.Empty<object>() },
            },
        });

        return JsonSerializer.Serialize(new
        {
            id = Guid.NewGuid().ToString(),
            name,
            version = "1.0.0",
            definitionJson = SeededWorkflow.WellFormed(definition),
            inputs = new object[]
            {
                new { name = "armed", label = "Armed", required = true, @default = true, selector = new { type = "boolean" } },
                new { name = "level", label = "Level", required = true, @default = levelDefault, selector = new { type = "number" } },
                new { name = "window", label = "Window", required = true, @default = new { start = "08:00", end = "09:00" }, selector = new { type = "time_range" } },
            },
        });
    }

    private static string BuildDeviceInputWorkflowJson(string name)
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "start", blockTypeId = "WorkflowInput", position = new { x = 160, y = 160 }, configuration = new { } },
                new
                {
                    id = "act",
                    blockTypeId = "SetRawDeviceProperty",
                    position = new { x = 400, y = 160 },
                    configuration = new Dictionary<string, object>
                    {
                        ["DeviceId"] = "{{input.device}}",
                        ["PropertyKey"] = "state",
                        ["Value"] = "true",
                    },
                },
            },
            edges = new object[]
            {
                new { id = "start->act", sourceNodeId = "start", targetNodeId = "act", mappings = Array.Empty<object>() },
            },
        });

        return JsonSerializer.Serialize(new
        {
            id = Guid.NewGuid().ToString(),
            name,
            version = "1.0.0",
            definitionJson = SeededWorkflow.WellFormed(definition),
            inputs = new object[]
            {
                new
                {
                    name = "device",
                    label = "Device",
                    required = true,
                    selector = new { type = "device", capability = "state", deviceType = "Light" },
                },
            },
        });
    }

    [Fact]
    public async Task Install_emits_blueprint_installed_audit_entry()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedCacheEntryAsync("scene-runner", "1.0.0", "Scene Runner",
            contentJson: BuildMinimalWorkflowJson("Scene Runner"));

        var installReq = new InstallBlueprintWithInputsRequest(Version: "1.0.0", InputBindings: null, NewName: null, FolderId: null);
        var installResponse = await client.PostAsJsonAsync(
            $"/api/blueprints/marketplace/{repoId}/scene-runner/install",
            installReq);
        installResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var audit = await db.AuditEntries
            .FirstOrDefaultAsync(e => e.EventType == "blueprint.installed");

        audit.Should().NotBeNull();
    }

    [Fact]
    public async Task Install_returns_404_for_unknown_blueprint()
    {
        await factory.SeedHouseholdMemberAsync();
        var repoId = Guid.NewGuid();

        var installReq = new InstallBlueprintWithInputsRequest(Version: "1.0.0", InputBindings: null, NewName: null, FolderId: null);
        var response = await client.PostAsJsonAsync(
            $"/api/blueprints/marketplace/{repoId}/nonexistent-bp/install",
            installReq);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private async Task<(Guid repoId, Guid entryId)> SeedCacheEntryAsync(
        string blueprintId,
        string version,
        string name,
        string repoName = "Test Repo",
        string? contentJson = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var repoId = Guid.NewGuid();
        var repo = new BlueprintRepository(
            repoId, repoName, "https://github.com/test/blueprints", "main", "/",
            null, true, BlueprintTrustLevel.Community, TestAuthHandler.UserId, factory.Clock.UtcNow);
        db.BlueprintRepositories.Add(repo);

        var manifestEntry = new
        {
            id = blueprintId,
            name,
            version,
            file = $"{blueprintId}.json",
            checksum = "abc123",
            tags = Array.Empty<string>(),
            minPlatformVersion = (string?)null,
            author = "Test Author",
            description = $"Description for {name}"
        };

        var entryId = Guid.NewGuid();
        var entry = new BlueprintCacheEntry(
            entryId, repoId, blueprintId, version,
            "sha256-abc123",
            false,
            factory.Clock.UtcNow);
        db.BlueprintCacheEntries.Add(entry);

        await db.SaveChangesAsync();

        var objectStorageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
        var cacheStorage = objectStorageProvider.ForCore("blueprint-cache");
        await cacheStorage.PutBytesAsync(entry.ManifestKey,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestEntry)), options: null);
        await cacheStorage.PutBytesAsync(entry.ContentKey,
            Encoding.UTF8.GetBytes(contentJson ?? BuildMinimalWorkflowJson(name)), options: null);

        return (repoId, entryId);
    }

    private static string BuildMinimalWorkflowJson(string name)
    {
        return JsonSerializer.Serialize(new
        {
            id = Guid.NewGuid().ToString(),
            name,
            version = "1.0.0",
            definitionJson = SeededWorkflow.StartOnly
        });
    }
}
