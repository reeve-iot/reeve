using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.PluginAbstractions.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.IntegrationTests.ClusterCapture;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowServiceCaptureTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    private static readonly string Moved = SeededWorkflow.StartOnly.Replace("\"x\":0", "\"x\":40", StringComparison.Ordinal);

    [Fact]
    public async Task Auto_publish_and_rollback_on_the_captured_workflow_context_are_logged()
    {
        await using var scope = world.Scope();
        var service = scope.ServiceProvider.GetRequiredService<IWorkflowService>();
        var created = await service.CreateWorkflowAsync(world.UserId,
            new CreateWorkflowRequest($"captured publish {Guid.NewGuid():N}", null, SeededWorkflow.StartOnly, null, null));
        created.VersionPublished.Should().BeTrue("a create publishes its first version, which is a promote on the captured context");
        var id = created.Workflow.Id;
        var firstVersion = created.VersionId;
        var beforePublish = await world.HighestSeqAsync();

        var updated = await service.UpdateWorkflowAsync(world.UserId, id,
            new UpdateWorkflowRequest(created.Workflow.Name, null, Moved, null, null, AutoPublish: true));

        updated.VersionPublished.Should().BeTrue();
        (await service.GetWorkflowAsync(world.UserId, id)).CurrentVersionId.Should().Be(updated.VersionId?.ToString()).And.NotBe(firstVersion?.ToString());
        (await world.EntriesAfterAsync(beforePublish)).Should().Contain(entry => entry.Type == "workflow");

        var beforeRollback = await world.HighestSeqAsync();
        var rolledBack = await service.RollbackWorkflowAsync(world.UserId, id, 1);

        var current = await service.GetWorkflowAsync(world.UserId, id);
        current.CurrentVersionId.Should().Be(rolledBack.CurrentVersionId?.ToString()).And.NotBe(updated.VersionId?.ToString(),
            "a rollback publishes a new copy of version 1 rather than moving back to it");
        current.DefinitionJson.Should().Be((await service.GetWorkflowVersionAsync(world.UserId, id, 1)).DefinitionJson)
            .And.NotBe((await service.GetWorkflowVersionAsync(world.UserId, id, 2)).DefinitionJson, "the copy carries version 1's definition");
        (await world.EntriesAfterAsync(beforeRollback)).Should().Contain(entry => entry.Type == "workflow");
    }

    [Fact]
    public async Task A_bundle_import_appends_every_imported_workflow_beside_its_scenes()
    {
        await using var scope = world.Scope();
        var bundles = (WorkflowBundleService)scope.ServiceProvider.GetRequiredService<IWorkflowBundleService>();
        var bundle = await bundles.ExportBundleAsync(world.UserId, [world.WorkflowId, world.SecondWorkflowId], [world.SceneId]);
        var converted = await WorkflowBundleService.ConvertFormRequestToBundleImportAsync(bundle, new BundleImportFormRequest(null, null, null, null, null));
        var request = converted with
        {
            SceneNameOverrides = converted.Scenes.Keys.ToDictionary(slug => slug, _ => $"Imported {Guid.NewGuid():N}"),
        };
        var before = await world.HighestSeqAsync();

        var result = await bundles.ImportBundleAsync(world.UserId, bundle, request);

        var entries = await world.EntriesAfterAsync(before);
        result.WorkflowIds.Should().HaveCount(2);
        result.SceneIds.Should().HaveCount(1);
        foreach (var workflow in result.WorkflowIds)
            entries.Should().Contain(("workflow", workflow.ToString()));
        foreach (var scene in result.SceneIds)
            entries.Should().Contain(("matter_bridge", scene.ToString()));
    }

    [Fact]
    public async Task Building_the_demo_content_appends_every_workflow_it_seeds()
    {
        DemoContentTarget target;
        IReadOnlyDictionary<string, Guid> inventory;
        IReadOnlyDictionary<string, string> rooms;
        await using (var seed = world.Scope())
        {
            var (seededTarget, seededInventory, seededRooms) =
                await DemoContentBuilderTests.SeedInventoryAsync(seed.ServiceProvider.GetRequiredService<ReeveDbContext>());
            (target, inventory, rooms) = (seededTarget, seededInventory, seededRooms);
        }

        var before = await world.HighestSeqAsync();
        await using (var build = world.Scope())
        {
            await build.ServiceProvider.GetRequiredService<DemoContentBuilder>().BuildAsync(target, inventory, rooms, CancellationToken.None);
        }

        await using var read = world.Scope();
        var seeded = await read.ServiceProvider.GetRequiredService<WorkflowDbContext>().Workflows.AsNoTracking()
            .Where(workflow => workflow.CreatedByUserId == target.WorkflowOwnerUserId)
            .Select(workflow => workflow.Id)
            .ToListAsync();
        var entries = await world.EntriesAfterAsync(before);
        seeded.Should().NotBeEmpty();
        foreach (var workflow in seeded)
            entries.Should().Contain(("workflow", workflow.ToString()));
    }
}
