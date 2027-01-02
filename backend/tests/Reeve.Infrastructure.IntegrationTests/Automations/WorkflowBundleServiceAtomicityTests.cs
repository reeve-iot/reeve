using System.IO.Compression;
using Reeve.Infrastructure.Configuration.Managed;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.Automations;
using Xunit;
using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowBundleServiceAtomicityTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private const string ValidDefinition = "{\"nodes\":[{\"id\":\"start\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}}],\"edges\":[]}";

    internal static WorkflowService CreateWorkflowService(ReeveDbContext db)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);

        var blocks = new WorkflowBlockRegistry([], [], true);
        return new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blocks), WorkflowContextForTests.CatalogOver(db, blocks), clock, blocks, Substitute.For<IAuditWriter>(), WorkflowContextForTests.SettlementsFor(db), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db), WorkflowContextForTests.NamesFor(db));
    }

    internal static WorkflowBundleService CreateBundleService(ReeveDbContext db, IWorkflowService workflowService) =>
        CreateBundleService(db, workflowService, DeploymentCapabilities.All);

    internal static WorkflowBundleService CreateBundleService(ReeveDbContext db, IWorkflowService workflowService, Reeve.Application.Configuration.IDeploymentCapabilities capabilities)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new WorkflowBundleService(db, db.WorkflowStore(), clock, workflowService,
            WorkflowContextForTests.DraftPublisherFor(db, new WorkflowBlockRegistry([], [], true)),
            new Reeve.Infrastructure.Devices.ModelFindings.ObjectFindings(db, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>()),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(new WorkflowBlockRegistry([], [], true), null), capabilities, NSubstitute.Substitute.For<Reeve.Application.Scenes.ISceneService>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), WorkflowContextForTests.NamesFor(db));
    }

    private const string DefinitionThatDoesNotCompile =
        "{\"nodes\":[{\"id\":\"start\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}}," +
        "{\"id\":\"end\",\"blockTypeId\":\"WorkflowOutput\",\"position\":{\"x\":1,\"y\":0},\"configuration\":{}}]," +
        "\"edges\":[{\"id\":\"e1\",\"sourceNodeId\":\"start\",\"targetNodeId\":\"end\"," +
        "\"mappings\":{\"Result\":{\"type\":\"literal\",\"literalValue\":\"x\"}}}]}";

    internal static WorkflowExportDto Workflow(string name, string definitionJson = ValidDefinition) => new(
        SchemaVersion: "1.0",
        ExportedAtUtc: Now,
        Name: name,
        Description: null,
        DefinitionJson: definitionJson,
        InputParametersJson: null,
        OutputParametersJson: null);

    private static SceneExportDto Scene(string name) => new(
        SchemaVersion: "1.0",
        ExportedAtUtc: Now,
        Name: name,
        Description: null,
        Icon: null,
        Color: null,
        IsEnabled: true,
        Actions: []);

    internal static byte[] BuildBundle(
        IReadOnlyDictionary<string, WorkflowExportDto> workflows,
        IReadOnlyDictionary<string, SceneExportDto> scenes)
    {
        var manifest = new
        {
            schemaVersion = "1.0",
            name = "Atomic Bundle",
            description = (string?)null,
            author = (string?)null,
            license = (string?)null,
            createdAtUtc = Now,
            requiredPluginIds = Array.Empty<string>(),
            workflows = workflows.Keys.Select(slug => new { slug, name = "WF", description = (string?)null }).ToArray(),
            scenes = scenes.Keys.Select(slug => new { slug, name = "Scene", description = (string?)null }).ToArray()
        };

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "manifest.json", JsonSerializer.Serialize(manifest));

            foreach (var (slug, _) in workflows)
            {
                WriteEntry(zip, $"workflows/{slug}.json", JsonSerializer.Serialize(Workflow("WF")));
            }

            foreach (var (slug, scene) in scenes)
            {
                WriteEntry(zip, $"scenes/{slug}.json", JsonSerializer.Serialize(scene));
            }
        }

        return ms.ToArray();
    }

    private static void WriteEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path);
        using var s = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        s.Write(bytes, 0, bytes.Length);
    }

    internal static BundleImportRequest BuildImportRequest(
        IReadOnlyDictionary<string, WorkflowExportDto> workflows,
        IReadOnlyDictionary<string, SceneExportDto> scenes)
    {
        var manifest = new BundleManifest(
            "1.0", "Atomic Bundle", null, null, null, Now,
            [],
            workflows.Keys.Select(slug => new BundleManifestItem(slug, "WF", null)).ToArray(),
            scenes.Keys.Select(slug => new BundleManifestItem(slug, "Scene", null)).ToArray());

        return new BundleImportRequest(
            Manifest: manifest,
            Workflows: workflows,
            Scenes: scenes,
            DeviceIdMapping: null,
            RoomIdMapping: null,
            WorkflowNameOverrides: null,
            SceneNameOverrides: null,
            FolderId: null);
    }

    [Fact]
    public async Task Import_scene_name_collision_rolls_back_workflow_and_scene()
    {
        var db = await TestDbContextFactory.CreateAsync(nameof(Import_scene_name_collision_rolls_back_workflow_and_scene));
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);

        var workflowService = CreateWorkflowService(db);
        var bundleService = CreateBundleService(db, workflowService);

        var workflows = new Dictionary<string, WorkflowExportDto>
        {
            ["good-workflow"] = Workflow("Perfectly Fine Workflow"),
        };
        var scenes = new Dictionary<string, SceneExportDto>
        {
            ["scene-a"] = Scene("Duplicate Scene Name"),
            ["scene-b"] = Scene("Duplicate Scene Name"),
        };

        var bundle = BuildBundle(workflows, scenes);
        var importRequest = BuildImportRequest(workflows, scenes);

        var act = async () => await bundleService.ImportBundleAsync(userId, bundle, importRequest);

        (await act.Should().ThrowAsync<DuplicateResourceException>(
                "a scene name taken twice is named to the caller"))
            .WithInnerException<DbUpdateException>(
                "the duplicate scene name violates the scenes.name unique index only at SaveChanges");

        await using var verifyDb = await TestDbContextFactory.CreateAsync(
            nameof(Import_scene_name_collision_rolls_back_workflow_and_scene), ensureFresh: false);

        (await verifyDb.WorkflowStore().Workflows.CountAsync(w => w.CreatedByUserId == userId))
            .Should().Be(0, "a mid-import failure must roll back the workflow written earlier in the same transaction");
        (await verifyDb.WorkflowStore().WorkflowVersions.CountAsync())
            .Should().Be(0, "the workflow version written in the aborted transaction must roll back too");
        (await verifyDb.Scenes.CountAsync(s => s.CreatedByUserId == userId))
            .Should().Be(0, "no scene from the bundle may survive — the whole transaction rolled back");

        await db.DisposeAsync();
    }

    [Fact]
    public async Task Import_with_C_sharp_scripting_switched_off_refuses_a_bundle_that_holds_a_script_node_and_writes_nothing()
    {
        var db = await TestDbContextFactory.CreateAsync(nameof(Import_with_C_sharp_scripting_switched_off_refuses_a_bundle_that_holds_a_script_node_and_writes_nothing));
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var bundleService = CreateBundleService(db, CreateWorkflowService(db), DeploymentCapabilities.Off(CapabilitySwitches.CSharpScripting));
        const string scriptDefinition = "{\"nodes\":[{\"id\":\"start\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}}," +
            "{\"id\":\"script\",\"blockTypeId\":\"CSharpScript\",\"position\":{\"x\":1,\"y\":0},\"configuration\":{\"Code\":\"return 1;\"}}],\"edges\":[]}";
        var workflows = new Dictionary<string, WorkflowExportDto>
        {
            ["plain"] = Workflow("Plain"),
            ["scripted"] = Workflow("Scripted", scriptDefinition),
        };
        var scenes = new Dictionary<string, SceneExportDto>();

        var act = async () => await bundleService.ImportBundleAsync(userId, BuildBundle(workflows, scenes), BuildImportRequest(workflows, scenes));

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be(CapabilitySwitches.CSharpScripting.Capability);
        (await db.WorkflowStore().Workflows.CountAsync()).Should().Be(0, "the refusal comes before anything is written, so the plain workflow is not imported either");

        await db.DisposeAsync();
    }

    [Fact]
    public async Task Import_all_valid_commits_every_workflow_and_scene()
    {
        var db = await TestDbContextFactory.CreateAsync(nameof(Import_all_valid_commits_every_workflow_and_scene));
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);

        var workflowService = CreateWorkflowService(db);
        var bundleService = CreateBundleService(db, workflowService);

        var workflows = new Dictionary<string, WorkflowExportDto>
        {
            ["wf-one"] = Workflow("Workflow One"),
            ["wf-two"] = Workflow("Workflow Two"),
        };
        var scenes = new Dictionary<string, SceneExportDto>
        {
            ["scene-one"] = Scene("Scene One"),
        };

        var bundle = BuildBundle(workflows, scenes);
        var importRequest = BuildImportRequest(workflows, scenes);

        var result = await bundleService.ImportBundleAsync(userId, bundle, importRequest);

        result.WorkflowIds.Should().HaveCount(2);
        result.SceneIds.Should().HaveCount(1);
        result.Workflows.Should().NotBeEmpty().And.OnlyContain(w => w.VersionPublished, "each is published once the import commits");

        await using var verifyDb = await TestDbContextFactory.CreateAsync(
            nameof(Import_all_valid_commits_every_workflow_and_scene), ensureFresh: false);

        (await verifyDb.WorkflowStore().Workflows.CountAsync(w => w.CreatedByUserId == userId)).Should().Be(2);
        (await verifyDb.WorkflowStore().WorkflowVersions.CountAsync()).Should().Be(2);
        (await verifyDb.WorkflowStore().Workflows.CountAsync(w => w.CreatedByUserId == userId && w.CurrentVersionId != null))
            .Should().Be(2);
        (await verifyDb.Scenes.CountAsync(s => s.CreatedByUserId == userId)).Should().Be(1);
        (await verifyDb.Scenes.Where(s => s.CreatedByUserId == userId).Select(s => s.BypassExecutorPermissions).SingleAsync())
            .Should().BeFalse("an imported scene runs with the permissions of whoever activates it");

        await db.DisposeAsync();
    }

    [Fact]
    public async Task Import_refuses_the_whole_bundle_when_one_workflow_does_not_compile_and_writes_nothing()
    {
        var dbName = nameof(Import_refuses_the_whole_bundle_when_one_workflow_does_not_compile_and_writes_nothing);
        var db = await TestDbContextFactory.CreateAsync(dbName);
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);

        var bundleService = CreateBundleService(db, CreateWorkflowService(db));
        var workflows = new Dictionary<string, WorkflowExportDto>
        {
            ["wf-one"] = Workflow("Workflow One"),
            ["wf-broken"] = Workflow("Broken Workflow", DefinitionThatDoesNotCompile),
            ["wf-three"] = Workflow("Workflow Three"),
        };
        var scenes = new Dictionary<string, SceneExportDto> { ["scene-one"] = Scene("Scene One") };

        var act = () => bundleService.ImportBundleAsync(
            userId, BuildBundle(workflows, scenes), BuildImportRequest(workflows, scenes));

        var refused = (await act.Should().ThrowAsync<BundleWorkflowRefusedException>()).Which;
        refused.Slug.Should().Be("wf-broken");
        refused.InnerException.Should().BeOfType<ReeveWorkflow.Core.Compilation.WorkflowDoesNotCompileException>();
        refused.Diagnostics.Should().Contain(d => d.RuleId == ReeveWorkflow.Core.Compilation.CompilationRules.WirePortUnknown);

        await using var verifyDb = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false);
        (await verifyDb.WorkflowStore().Workflows.CountAsync()).Should().Be(0, "the bundle is one transaction, refused whole");
        (await verifyDb.Scenes.CountAsync()).Should().Be(0);

        await db.DisposeAsync();
    }

    [Fact]
    public async Task Two_replicas_importing_the_same_bundle_at_once_each_commit_and_publish_a_whole_set()
    {
        var dbName = nameof(Two_replicas_importing_the_same_bundle_at_once_each_commit_and_publish_a_whole_set);
        var setup = await TestDbContextFactory.CreateAsync(dbName);
        var userId = Guid.NewGuid();
        await setup.SeedUserAsync(userId);
        await setup.DisposeAsync();

        var workflows = new Dictionary<string, WorkflowExportDto>
        {
            ["wf-one"] = Workflow("Workflow One"),
            ["wf-two"] = Workflow("Workflow Two"),
            ["wf-three"] = Workflow("Workflow Three"),
        };
        var scenes = new Dictionary<string, SceneExportDto>();
        var bundle = BuildBundle(workflows, scenes);

        await using var replicaA = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false);
        await using var replicaB = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false);
        var imports = await Task.WhenAll(
            Task.Run(() => CreateBundleService(replicaA, CreateWorkflowService(replicaA))
                .ImportBundleAsync(userId, bundle, BuildImportRequest(workflows, scenes))),
            Task.Run(() => CreateBundleService(replicaB, CreateWorkflowService(replicaB))
                .ImportBundleAsync(userId, bundle, BuildImportRequest(workflows, scenes))));

        imports.Should().NotBeEmpty().And.OnlyContain(r => r.Workflows.Count == 3 && r.Workflows.All(w => w.VersionPublished),
            "each replica's import commits its own whole set and publishes every one of it");
        imports[0].WorkflowIds.Should().NotIntersectWith(imports[1].WorkflowIds);

        await using var verifyDb = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false);
        (await verifyDb.WorkflowStore().Workflows.CountAsync(w => w.CreatedByUserId == userId)).Should().Be(6);
        (await verifyDb.WorkflowStore().Workflows.CountAsync(w => w.CreatedByUserId == userId && w.CurrentVersionId == null))
            .Should().Be(0, "no workflow of either set is left half published");
    }

    private static string CallerOf(Guid callee) =>
        $$$"""{"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},{"id":"call","blockTypeId":"SubWorkflow","position":{"x":200,"y":0},"configuration":{"WorkflowId":"{{{callee}}}"}}],"edges":[{"id":"e1","sourceNodeId":"start","targetNodeId":"call","mappings":{}}]}""";

    [Fact]
    public async Task A_failed_remap_after_the_commit_is_that_workflows_own_outcome_and_the_rest_still_publish()
    {
        var db = await TestDbContextFactory.CreateAsync(nameof(A_failed_remap_after_the_commit_is_that_workflows_own_outcome_and_the_rest_still_publish));
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        var blocks = new WorkflowBlockRegistry([new Reeve.Infrastructure.Automations.Blocks.AuthorizingSubWorkflowBlockFactory()], [], true);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var real = new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blocks), WorkflowContextForTests.CatalogOver(db, blocks), clock, blocks, Substitute.For<IAuditWriter>(), WorkflowContextForTests.SettlementsFor(db), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db), WorkflowContextForTests.NamesFor(db));
        var service = Substitute.For<IWorkflowService>();
        service.ValidateWorkflowImportAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call => real.ValidateWorkflowImportAsync(call.ArgAt<string?>(0), call.ArgAt<string?>(1), call.ArgAt<string?>(2), call.ArgAt<CancellationToken>(3)));
        service.ImportWorkflowAsync(Arg.Any<Guid>(), Arg.Any<WorkflowImportRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => real.ImportWorkflowAsync(call.ArgAt<Guid>(0), call.ArgAt<WorkflowImportRequest>(1), call.ArgAt<CancellationToken>(2)));
        service.UpdateWorkflowAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<UpdateWorkflowRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<UpdateWorkflowRequest>(2).Name == "Mutual B"
                ? throw new InvalidOperationException("the update failed")
                : real.UpdateWorkflowAsync(call.ArgAt<Guid>(0), call.ArgAt<Guid>(1), call.ArgAt<UpdateWorkflowRequest>(2), call.ArgAt<CancellationToken>(3)));
        var bundleService = new WorkflowBundleService(db, db.WorkflowStore(), clock, service,
            WorkflowContextForTests.DraftPublisherFor(db, blocks),
            new Reeve.Infrastructure.Devices.ModelFindings.ObjectFindings(db, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>()),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blocks, null), DeploymentCapabilities.All, NSubstitute.Substitute.For<Reeve.Application.Scenes.ISceneService>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), WorkflowContextForTests.NamesFor(db));

        var (sourceA, sourceB) = (Guid.NewGuid(), Guid.NewGuid());
        var workflows = new Dictionary<string, WorkflowExportDto>
        {
            ["a"] = Workflow("Mutual A", CallerOf(sourceB)),
            ["b"] = Workflow("Mutual B", CallerOf(sourceA)),
            ["c"] = Workflow("Plain C"),
        };
        var manifest = new BundleManifest("1.0", "Bundle", null, null, null, Now, [],
            [new BundleManifestItem("a", "A", null, sourceA), new BundleManifestItem("b", "B", null, sourceB), new BundleManifestItem("c", "C", null)], []);
        var request = BuildImportRequest(workflows, new Dictionary<string, SceneExportDto>()) with { Manifest = manifest };

        var result = await bundleService.ImportBundleAsync(userId, BuildBundle(workflows, new Dictionary<string, SceneExportDto>()), request);

        db.ClearBoth();
        var stored = await db.WorkflowStore().Workflows.AsNoTracking().ToDictionaryAsync(w => w.Name);
        result.WorkflowIds.Should().HaveCount(3, "the import committed, so every copy is answered");
        var byId = result.Workflows.ToDictionary(w => w.WorkflowId);
        byId[stored["Mutual B"].Id].Outcome.Should().Be(WorkflowSaveOutcome.DraftNotJudged);
        byId[stored["Mutual B"].Id].Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be("bundle-calls-not-pointed");
        byId[stored["Mutual A"].Id].Outcome.Should().Be(WorkflowSaveOutcome.DraftDoesNotCompile, "its callee has no current version, which the publish says itself");
        byId[stored["Plain C"].Id].Outcome.Should().Be(WorkflowSaveOutcome.Published, "a workflow the failed remap does not touch still publishes");
        stored["Plain C"].CurrentVersionId.Should().NotBeNull();
        stored["Mutual B"].CurrentVersionId.Should().BeNull("a draft that names the exporter's ids is never published");
    }
}
