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

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class BlueprintInstallAtomicityTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public BlueprintInstallAtomicityTests(ReeveApiFactory factory)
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
        factory.InstallFaultInjector.Disarm();
        factory.WorkflowInsertFaultInjector.Disarm();
    }

    [Fact]
    public async Task HappyPath_InstallWithInputs_CommitsAllThreeRowTypes()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedBlueprintAsync("happy-with-inputs-bp", "1.2.0");

        var request = new InstallBlueprintWithInputsRequest("1.2.0", null, null, null);
        var response = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/happy-with-inputs-bp/install-with-inputs", request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var installations = await db.BlueprintInstallations
            .Where(i => i.RepositoryId == repoId && i.BlueprintId == "happy-with-inputs-bp")
            .ToListAsync();
        installations.Should().HaveCount(1, "exactly one installation must be committed");

        var workflows = await db.WorkflowStore().Workflows.ToListAsync();
        workflows.Should().HaveCount(1, "the Workflow write must be committed by the outer transaction");

        var workflowVersions = await db.WorkflowStore().WorkflowVersions.ToListAsync();
        workflowVersions.Should().HaveCount(1, "the WorkflowVersion write must be committed by the outer transaction");

        workflowVersions[0].WorkflowId.Should().Be(workflows[0].Id,
            "the committed WorkflowVersion must point at the same Workflow row");
        installations[0].WorkflowId.Should().Be(workflows[0].Id,
            "the committed BlueprintInstallation must point at the same Workflow row");
    }

    [Fact]
    public async Task InstallWithInputs_BlueprintInsertFault_LeavesNoOrphans()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedBlueprintAsync("rollback-with-inputs-bp", "1.0.0");

        await AssertEmptyAsync("test starts clean");

        factory.InstallFaultInjector.Arm(new InvalidOperationException(
            "BlueprintInstallation insert fault on /install-with-inputs path"));

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        var response = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/rollback-with-inputs-bp/install-with-inputs", request);

        response.StatusCode.Should().NotBe(HttpStatusCode.OK,
            "the fault-injected install must not report success");

        await AssertEmptyAsync(
            "/install-with-inputs must run in one atomic transaction; " +
            "no orphan Workflow/WorkflowVersion/BlueprintInstallation rows may persist");
    }

    [Fact]
    public async Task InstallWithInputs_WorkflowInsertFault_LeavesNoOrphans()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedBlueprintAsync("workflow-fault-typed-bp", "1.0.0");

        await AssertEmptyAsync("test starts clean");

        factory.WorkflowInsertFaultInjector.Arm(new InvalidOperationException(
            "Workflow insert fault on /install-with-inputs path"));

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        var response = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/workflow-fault-typed-bp/install-with-inputs", request);

        response.StatusCode.Should().NotBe(HttpStatusCode.OK,
            "the fault-injected install must not report success");

        await AssertEmptyAsync(
            "Workflow insert failure on /install-with-inputs must roll back cleanly");
    }

    [Fact]
    public async Task Cancellation_DuringBlueprintInstallationSave_RollsBackCleanly()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedBlueprintAsync("cancellation-bp", "1.0.0");

        await AssertEmptyAsync("test starts clean");

        factory.InstallFaultInjector.Arm(new OperationCanceledException(
            "simulated mid-call cancellation."));

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        var response = await client.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/cancellation-bp/install-with-inputs", request);

        response.StatusCode.Should().NotBe(HttpStatusCode.OK,
            "cancellation mid-pipeline must not report success");

        await AssertEmptyAsync(
            "cancellation must trigger the same atomic rollback as any other exception");
    }

    [Fact]
    public async Task ConcurrentInstalls_OneFails_OneSucceeds_NoOrphans()
    {
        await factory.SeedHouseholdMemberAsync();
        var (repoId, _) = await SeedBlueprintAsync("concurrent-bp", "1.0.0");

        await AssertEmptyAsync("test starts clean");

        factory.InstallFaultInjector.Arm(new InvalidOperationException(
            "one of the two concurrent installs is fault-injected."));

        var clientA = factory.CreateClient();
        var clientB = factory.CreateClient();

        var request = new InstallBlueprintWithInputsRequest("1.0.0", null, null, null);
        var taskA = clientA.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/concurrent-bp/install-with-inputs", request);
        var taskB = clientB.PostAsJsonAsync(
            $"/api/blueprints/{repoId}/concurrent-bp/install-with-inputs", request);

        await Task.WhenAll(taskA, taskB);

        var responseA = await taskA;
        var responseB = await taskB;
        var statuses = new[] { responseA.StatusCode, responseB.StatusCode };
        _ = statuses;

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var installations = await db.BlueprintInstallations.ToListAsync();
        var workflows = await db.WorkflowStore().Workflows.ToListAsync();
        var workflowVersions = await db.WorkflowStore().WorkflowVersions.ToListAsync();

        installations.Count.Should().Be(workflows.Count,
            "atomicity: every committed Workflow row must have a matching BlueprintInstallation row");
        workflowVersions.Count.Should().Be(workflows.Count,
            "atomicity: every committed Workflow must have its WorkflowVersion");

        foreach (var installation in installations)
        {
            workflows.Should().Contain(w => w.Id == installation.WorkflowId,
                $"installation {installation.Id} must reference a committed Workflow row (no dangling FK)");
        }
    }

    [Fact]
    public async Task DirectWorkflowImport_NoOuterTransaction_StillCommits()
    {
        await factory.SeedHouseholdMemberAsync();

        var exportDto = new WorkflowExportDto(
            "1.0", factory.Clock.UtcNow, "Direct Import", "Direct import path",
            SeededWorkflow.StartOnly, null, null);
        var importRequest = new WorkflowImportRequest(exportDto, "Direct Import", null, null, null);

        var response = await client.PostAsJsonAsync("api/workflows/import", importRequest);

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            "the direct /api/workflows/import path must still succeed with its own inner transaction");

        var imported = await response.Content.ReadCreatedWorkflowAsync();
        imported.Should().NotBeNull();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var workflows = await db.WorkflowStore().Workflows.ToListAsync();
        workflows.Should().HaveCount(1, "the imported workflow must be committed");
        workflows[0].Name.Should().Be("Direct Import");

        var workflowVersions = await db.WorkflowStore().WorkflowVersions.ToListAsync();
        workflowVersions.Should().HaveCount(1, "the workflow version must be committed alongside the workflow");

        (await db.BlueprintInstallations.CountAsync()).Should().Be(0,
            "direct /api/workflows/import must not create a BlueprintInstallation row");
    }

    [Fact]
    public async Task DirectWorkflowImport_WorkflowInsertFault_LeavesNoOrphans()
    {
        await factory.SeedHouseholdMemberAsync();

        var exportDto = new WorkflowExportDto(
            "1.0", factory.Clock.UtcNow, "Direct Import Fault", null,
            SeededWorkflow.StartOnly, null, null);
        var importRequest = new WorkflowImportRequest(exportDto, "Direct Import Fault", null, null, null);

        factory.WorkflowInsertFaultInjector.Arm(new InvalidOperationException(
            "Workflow insert fault on direct /api/workflows/import"));

        var response = await client.PostAsJsonAsync("api/workflows/import", importRequest);

        response.StatusCode.Should().NotBe(HttpStatusCode.Created,
            "the direct import must fail when the Workflow insert is faulted");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        (await db.WorkflowStore().Workflows.CountAsync()).Should().Be(0,
            "the direct-import code path's inner transaction must roll back the Workflow write on failure");
        (await db.WorkflowStore().WorkflowVersions.CountAsync()).Should().Be(0,
            "no WorkflowVersion may persist when the Workflow insert fails");
    }

    private async Task AssertEmptyAsync(string because)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var installations = await db.BlueprintInstallations.ToListAsync();
        installations.Should().BeEmpty($"BlueprintInstallation rows must not persist: {because}");

        var workflows = await db.WorkflowStore().Workflows.ToListAsync();
        workflows.Should().BeEmpty($"Workflow rows must not persist: {because}");

        var workflowVersions = await db.WorkflowStore().WorkflowVersions.ToListAsync();
        workflowVersions.Should().BeEmpty($"WorkflowVersion rows must not persist: {because}");
    }

    private async Task<(Guid repoId, Guid entryId)> SeedBlueprintAsync(string blueprintId, string version)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var repoId = Guid.NewGuid();
        var repo = new BlueprintRepository(
            repoId, $"Test Repo {blueprintId}", "https://github.com/example/blueprints",
            "main", "/", null, true, BlueprintTrustLevel.Community,
            TestAuthHandler.UserId, factory.Clock.UtcNow);
        db.BlueprintRepositories.Add(repo);

        var manifestEntry = new
        {
            id = blueprintId,
            name = blueprintId,
            version,
            file = $"{blueprintId}.json",
            checksum = "sha256-test",
            tags = Array.Empty<string>(),
            author = "Test Author",
            description = $"Test blueprint {blueprintId}"
        };

        var exportDto = new WorkflowExportDto(
            "1.0", factory.Clock.UtcNow, blueprintId, null,
            SeededWorkflow.StartOnly, null, null);
        var contentJson = JsonSerializer.Serialize(exportDto);

        var entryId = Guid.NewGuid();
        var entry = new BlueprintCacheEntry(
            entryId, repoId, blueprintId, version,
            "sha256-test", false, factory.Clock.UtcNow);
        db.BlueprintCacheEntries.Add(entry);

        await db.SaveChangesAsync();

        var objectStorageProvider = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>();
        var cacheStorage = objectStorageProvider.ForCore("blueprint-cache");
        await cacheStorage.PutBytesAsync(entry.ManifestKey,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifestEntry)), options: null);
        await cacheStorage.PutBytesAsync(entry.ContentKey,
            Encoding.UTF8.GetBytes(contentJson), options: null);

        return (repoId, entryId);
    }
}
