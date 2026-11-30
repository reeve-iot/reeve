using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;
using CreateWorkflowRequest = ReeveWorkflow.Editor.CreateWorkflowRequest;
using UpdateWorkflowRequest = ReeveWorkflow.Editor.UpdateWorkflowRequest;

namespace Reeve.Infrastructure.IntegrationTests.ClusterCapture;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowCaptureTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    private static readonly string Moved = SeededWorkflow.StartOnly.Replace("\"x\":0", "\"x\":40", StringComparison.Ordinal);

    private static readonly string MovedAgain = SeededWorkflow.StartOnly.Replace("\"x\":0", "\"x\":80", StringComparison.Ordinal);

    private const string DoesNotCompile = "{\"nodes\":[{\"id\":\"in1\",\"blockTypeId\":\"WorkflowInput\",\"position\":{\"x\":0,\"y\":0},\"configuration\":{}},"
        + "{\"id\":\"n1\",\"blockTypeId\":\"Math\",\"position\":{\"x\":200,\"y\":0},\"configuration\":{\"A\":\"expr:${parameter.missing}\",\"B\":2,\"Op\":\"Add\"}}],"
        + "\"edges\":[{\"id\":\"c0\",\"sourceNodeId\":\"in1\",\"targetNodeId\":\"n1\",\"mappings\":{}}]}";

    [Fact]
    public async Task A_create_in_a_host_transaction_appends_the_workflow_when_the_host_commits()
    {
        var before = await world.HighestSeqAsync();
        Guid id;
        await using (var scope = world.Scope())
        {
            await using var transaction = await HostTransactionAsync(scope);
            var handover = ConfigWrite.Adopt(transaction);

            id = (await Editor(scope).CreateAsync(world.UserId, Definition("Created in a host transaction"))).Workflow.Id;

            (await world.EntriesAfterAsync(before)).Should().BeEmpty("the entry belongs to the host's commit, not to the write");
            await AppendHandedOverEntriesThenCommitAsync(scope, transaction, handover);
        }

        (await world.EntriesAfterAsync(before)).Should().BeEquivalentTo([("workflow", id.ToString()), ("workflow", (string?)null)],
            "the capture names the inserted row, and the seam's entry is keyless as the create's intent names no workflow yet");
    }

    [Fact]
    public async Task A_create_in_a_host_transaction_that_rolls_back_leaves_no_entry_and_no_row()
    {
        var before = await world.HighestSeqAsync();
        Guid id;
        await using (var scope = world.Scope())
        {
            await using var transaction = await HostTransactionAsync(scope);
            ConfigWrite.Adopt(transaction);

            id = (await Editor(scope).CreateAsync(world.UserId, Definition("Rolled back"))).Workflow.Id;

            await transaction.RollbackAsync();
        }

        (await world.EntriesAfterAsync(before)).Should().BeEmpty();
        (await world.ScalarAsync($"SELECT count(*) FROM automation.workflows WHERE id = '{id}'")).Should().Be(0L);
    }

    [Fact]
    public async Task Making_a_version_current_in_a_host_transaction_appends_the_workflow()
    {
        var id = await CreatePublishedAsync("Re-rendered");
        var before = await world.HighestSeqAsync();

        await using (var scope = world.Scope())
        {
            var host = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var workflowDb = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
            var seam = scope.ServiceProvider.GetRequiredService<IWorkflowEditorTransaction>();
            await using var transaction = await host.Database.BeginTransactionAsync();
            await using (await seam.BeginAsync())
            {
                await workflowDb.Workflows.Where(w => w.Id == id)
                    .ExecuteUpdateAsync(set => set.SetProperty(w => w.Revision, w => w.Revision + 1));
                var workflow = await workflowDb.Workflows.Include(w => w.CurrentVersion).FirstAsync(w => w.Id == id);
                var now = DateTimeOffset.UtcNow;
                var version = new WorkflowVersion(
                    Guid.NewGuid(), id, 2, Moved, null, null, world.UserId, now, isPublished: true, publishedAtUtc: now);
                workflowDb.WorkflowVersions.Add(version);
                workflow.SetCurrentVersion(version, now);
                workflow.SetDraftVersion(null, now);
                await workflowDb.SaveChangesAsync();
            }

            await transaction.CommitAsync();
        }

        (await world.EntriesAfterAsync(before)).Should().Equal([("workflow", id.ToString())]);
    }

    [Fact]
    public async Task A_delete_in_a_host_transaction_appends_the_workflow()
    {
        var id = await CreatePublishedAsync("Deleted in a host transaction");
        var before = await world.HighestSeqAsync();

        await using (var scope = world.Scope())
        {
            await using var transaction = await HostTransactionAsync(scope);
            var handover = ConfigWrite.Adopt(transaction);

            await Editor(scope).DeleteAsync(world.UserId, id);

            await AppendHandedOverEntriesThenCommitAsync(scope, transaction, handover);
        }

        (await world.EntriesAfterAsync(before)).Should().BeEquivalentTo(
            [("workflow", id.ToString()), ("workflow", (string?)null), ("workflow", (string?)null)],
            "the seam's entry is keyless as a delete has no intent, and reeve-cluster 3.3.0 logs the version cascade "
            + "reaching the SetNull CurrentVersionId as a keyless entry");
    }

    [Fact]
    public async Task An_update_in_a_host_transaction_appends_the_workflow_its_intent_names_at_the_host_commit()
    {
        var id = await CreatePublishedAsync("Edited in a host transaction");
        var before = await world.HighestSeqAsync();

        await using (var scope = world.Scope())
        {
            await using var transaction = await HostTransactionAsync(scope);
            var handover = ConfigWrite.Adopt(transaction);

            await Editor(scope).UpdateAsync(world.UserId, id, new UpdateWorkflowRequest(
                "Renamed", null, Moved, HostMetadata: new Dictionary<string, string> { ["label"] = "kept" }));

            (await world.EntriesAfterAsync(before)).Should().BeEmpty("the entry belongs to the host's commit, not to the write");
            await AppendHandedOverEntriesThenCommitAsync(scope, transaction, handover);
        }

        (await world.EntriesAfterAsync(before)).Should().Equal([("workflow", id.ToString())],
            "the capture sees nothing a peer rebuilds from, but ReeveWorkflow owes one entry per editor scope");
    }

    [Fact]
    public async Task Deleting_a_folder_appends_no_workflow_entry_for_the_workflows_it_releases()
    {
        Guid folderId;
        await using (var scope = world.Scope())
        {
            var folder = await scope.ServiceProvider.GetRequiredService<IAutomationFolderService>()
                .CreateFolderAsync(world.UserId, new CreateAutomationFolderRequest("Doomed", null, null));
            folderId = folder.Id;
            await Editor(scope).CreateAsync(world.UserId, new CreateWorkflowRequest(
                "In a folder", null, SeededWorkflow.StartOnly,
                HostMetadata: new Dictionary<string, string> { ["folderId"] = folderId.ToString("D") }));
        }

        var before = await world.HighestSeqAsync();
        await using (var scope = world.Scope())
        {
            await scope.ServiceProvider.GetRequiredService<IAutomationFolderService>().DeleteFolderAsync(world.UserId, folderId);
        }

        (await world.EntriesAfterAsync(before)).Where(entry => entry.Type == "workflow").Should().Equal(
            [("workflow", (string?)null)], "only the folder scope's keyless entry is owed, and no released workflow is named");
    }

    [Fact]
    public async Task Publishing_a_draft_appends_one_keyless_workflow_entry_and_moves_the_current_version()
    {
        var id = await SeedDraftAsync("Published draft");
        var currentBefore = await CurrentVersionAsync(id);
        var before = await world.HighestSeqAsync();

        await using (var scope = world.Scope())
        {
            await Editor(scope).PublishAsync(world.UserId, id);
        }

        (await world.EntriesAfterAsync(before)).Should().Equal([("workflow", (string?)null)]);
        (await CurrentVersionAsync(id)).Should().NotBe(currentBefore);
    }

    [Fact]
    public async Task A_rollback_appends_one_keyless_entry_for_the_copy_and_one_for_its_promote()
    {
        var id = await CreatePublishedAsync("Rolled back to its first version");
        await using (var scope = world.Scope())
        {
            await Editor(scope).UpdateAsync(world.UserId, id, new UpdateWorkflowRequest(
                "Rolled back to its first version", null, Moved, AutoPublish: true));
        }

        var before = await world.HighestSeqAsync();
        WorkflowEditResult result;
        await using (var scope = world.Scope())
        {
            result = await Editor(scope).RollbackAsync(world.UserId, id, 1);
        }

        result.VersionPublished.Should().BeTrue();
        (await world.EntriesAfterAsync(before)).Should().Equal([("workflow", (string?)null), ("workflow", (string?)null)]);
        (await CurrentVersionAsync(id)).Should().Be(result.VersionId!.Value, "the copy became current");
    }

    [Fact]
    public async Task A_publish_whose_append_fails_leaves_the_current_version_and_the_failure_reaches_the_caller()
    {
        var id = await SeedDraftAsync("Publish that fails", MovedAgain);
        var currentBefore = await CurrentVersionAsync(id);

        var failed = await world.AppendFailsAsync(
            services => Editor(services).PublishAsync(world.UserId, id), rollsBack: true);

        failed.Should().BeTrue("the editor must not swallow the append's failure");
        (await CurrentVersionAsync(id)).Should().Be(currentBefore);
    }

    [Fact]
    public async Task A_publish_refused_before_its_scope_appends_nothing()
    {
        Guid id;
        await using (var scope = world.Scope())
        {
            id = (await Editor(scope).CreateAsync(world.UserId, Definition("Draft that does not compile", DoesNotCompile))).Workflow.Id;
        }

        var before = await world.HighestSeqAsync();
        await using (var scope = world.Scope())
        {
            var publish = async () => await Editor(scope).PublishAsync(world.UserId, id);
            await publish.Should().ThrowAsync<WorkflowDoesNotCompileException>();
        }

        (await world.EntriesAfterAsync(before)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_owned_create_appends_the_workflow_and_a_keyless_entry_for_its_commit_and_its_promote()
    {
        var before = await world.HighestSeqAsync();
        Guid id;
        await using (var scope = world.Scope())
        {
            id = (await Editor(scope).CreateAsync(world.UserId, Definition("Created on its own"))).Workflow.Id;
        }

        var entries = await world.EntriesAfterAsync(before);
        entries.Should().NotBeEmpty().And.OnlyContain(entry => entry.Type == "workflow");
        entries.Should().Contain(("workflow", id.ToString()));
        entries.Count(entry => entry.Key is null).Should().BeGreaterThanOrEqualTo(2, "the create's commit and its promote each append one");
    }

    private static IWorkflowEditor Editor(AsyncServiceScope scope) => Editor(scope.ServiceProvider);

    private static Task<IDbContextTransaction> HostTransactionAsync(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Database.BeginTransactionAsync();

    private static async Task AppendHandedOverEntriesThenCommitAsync(AsyncServiceScope scope, IDbContextTransaction transaction, ConfigHandover handover)
    {
        await handover.AppendAsync(scope.ServiceProvider.GetRequiredService<IChangeLog>(), CancellationToken.None);
        await transaction.CommitAsync();
    }

    private static IWorkflowEditor Editor(IServiceProvider services) => services.GetRequiredService<IWorkflowEditor>();

    private static CreateWorkflowRequest Definition(string name, string? definition = null) =>
        new(name, null, definition ?? SeededWorkflow.StartOnly);

    private async Task<Guid> CreatePublishedAsync(string name)
    {
        await using var scope = world.Scope();
        return (await Editor(scope).CreateAsync(world.UserId, Definition(name))).Workflow.Id;
    }

    private async Task<Guid> SeedDraftAsync(string name, string? definition = null)
    {
        var id = await CreatePublishedAsync(name);
        await using var scope = world.Scope();
        await Editor(scope).UpdateAsync(world.UserId, id, new UpdateWorkflowRequest(name, null, definition ?? Moved, AutoPublish: false));
        return id;
    }

    private async Task<Guid> CurrentVersionAsync(Guid id) =>
        (Guid)(await world.ScalarAsync($"SELECT current_version_id FROM automation.workflows WHERE id = '{id}'"))!;
}
