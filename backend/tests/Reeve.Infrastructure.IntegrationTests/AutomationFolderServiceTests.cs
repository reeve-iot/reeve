using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class AutomationFolderServiceTests
{
    private readonly ISystemClock _clock = Substitute.For<ISystemClock>();

    public AutomationFolderServiceTests()
    {
        _clock.UtcNow.Returns(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task GetFoldersAsync_returns_empty_when_no_folders()
    {
        var db = TestDbContextFactory.Create(nameof(GetFoldersAsync_returns_empty_when_no_folders));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var service = new AutomationFolderService(db, db.WorkflowStore(), WorkflowContextForTests.TransactionFor(db), _clock, NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>());

        var result = await service.GetFoldersAsync(userId);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateFolderAsync_persists_folder()
    {
        var db = TestDbContextFactory.Create(nameof(CreateFolderAsync_persists_folder));
        var service = new AutomationFolderService(db, db.WorkflowStore(), WorkflowContextForTests.TransactionFor(db), _clock, NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>());
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var request = new CreateAutomationFolderRequest("My Folder", "folder", "#FF0000");

        var result = await service.CreateFolderAsync(userId, request);

        result.Name.Should().Be("My Folder");
        result.Icon.Should().Be("folder");
        result.Color.Should().Be("#FF0000");
        db.AutomationFolders.Should().ContainSingle(f => f.Id == result.Id);
    }

    [Fact]
    public async Task UpdateFolderAsync_updates_fields()
    {
        var db = TestDbContextFactory.Create(nameof(UpdateFolderAsync_updates_fields));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var folder = new AutomationFolder(Guid.NewGuid(), "Old", null, null, userId, DateTimeOffset.UtcNow);
        db.AutomationFolders.Add(folder);
        await db.SaveChangesAsync();
        var service = new AutomationFolderService(db, db.WorkflowStore(), WorkflowContextForTests.TransactionFor(db), _clock, NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>());

        var request = new UpdateAutomationFolderRequest("New", "new-icon", "#00FF00");
        var result = await service.UpdateFolderAsync(userId, folder.Id, request);

        result.Name.Should().Be("New");
        result.Icon.Should().Be("new-icon");
        result.Color.Should().Be("#00FF00");
    }

    [Fact]
    public async Task DeleteFolderAsync_removes_folder_and_unsets_folder_id_in_related_entities()
    {
        var db = TestDbContextFactory.Create(nameof(DeleteFolderAsync_removes_folder_and_unsets_folder_id_in_related_entities));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;
        var folder = new AutomationFolder(Guid.NewGuid(), "Folder", null, null, userId, now);
        db.AutomationFolders.Add(folder);

        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, now, folder.Id);
        await db.SeedWorkflowAsync(workflow);

        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflow.Id, null, true, false, userId, now, folder.Id);
        db.Automations.Add(automation);

        await db.SaveChangesAsync();
        var service = new AutomationFolderService(db, db.WorkflowStore(), WorkflowContextForTests.TransactionFor(db), _clock, NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>());

        await service.DeleteFolderAsync(userId, folder.Id);

        db.AutomationFolders.Should().BeEmpty();
        var updatedWf = await db.WorkflowStore().Workflows.FindAsync(workflow.Id);
        updatedWf!.HostMetadata.Should().BeNull();
        var updatedAuto = await db.Automations.FindAsync(automation.Id);
        updatedAuto!.FolderId.Should().BeNull();
    }

    [Fact]
    public async Task DeleteFolderAsync_clears_the_folder_key_of_its_own_workflows_and_nothing_else()
    {
        var db = TestDbContextFactory.Create(nameof(DeleteFolderAsync_clears_the_folder_key_of_its_own_workflows_and_nothing_else));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;
        var doomed = new AutomationFolder(Guid.NewGuid(), "Doomed", null, null, userId, now);
        var kept = new AutomationFolder(Guid.NewGuid(), "Kept", null, null, userId, now);
        db.AutomationFolders.AddRange(doomed, kept);
        var inDoomed = SeededWorkflow.New(Guid.NewGuid(), "In doomed", null, "{}", null, null, true, userId, now, doomed.Id);
        var inKept = SeededWorkflow.New(Guid.NewGuid(), "In kept", null, "{}", null, null, true, userId, now, kept.Id);
        var atRoot = SeededWorkflow.New(Guid.NewGuid(), "At root", null, "{}", null, null, true, userId, now, null);
        var withOtherKey = SeededWorkflow.New(Guid.NewGuid(), "With another key", null, "{}", null, null, true, userId, now, doomed.Id);
        foreach (var workflow in new[] { inDoomed, inKept, atRoot, withOtherKey })
            await db.SeedWorkflowAsync(workflow);
        await db.SaveChangesAsync();
        await db.WorkflowStore().Database.ExecuteSqlAsync(
            $"UPDATE automation.workflows SET host_metadata = jsonb_build_object('folderId', {doomed.Id.ToString("D")}, 'note', 'by hand') WHERE id = {withOtherKey.Id}");
        var service = new AutomationFolderService(db, db.WorkflowStore(), WorkflowContextForTests.TransactionFor(db), _clock, NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>());

        await service.DeleteFolderAsync(userId, doomed.Id);

        var stored = await db.WorkflowStore().Workflows.AsNoTracking().ToDictionaryAsync(w => w.Id, w => w.HostMetadata);
        stored[inDoomed.Id].Should().BeNull("an emptied map is stored as null, as the library stores an empty one");
        stored[atRoot.Id].Should().BeNull();
        stored[inKept.Id].Should().Equal(new Dictionary<string, string> { ["folderId"] = kept.Id.ToString("D") });
        stored[withOtherKey.Id].Should().Equal(new Dictionary<string, string> { ["note"] = "by hand" });
    }

    [Fact]
    public async Task DeleteFolderAsync_moves_the_revision_of_the_workflows_it_unfiles_and_of_no_other()
    {
        var db = TestDbContextFactory.Create(nameof(DeleteFolderAsync_moves_the_revision_of_the_workflows_it_unfiles_and_of_no_other));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;
        var doomed = new AutomationFolder(Guid.NewGuid(), "Doomed", null, null, userId, now);
        var kept = new AutomationFolder(Guid.NewGuid(), "Kept", null, null, userId, now);
        db.AutomationFolders.AddRange(doomed, kept);
        var inDoomed = SeededWorkflow.New(Guid.NewGuid(), "In doomed", null, "{}", null, null, true, userId, now, doomed.Id);
        var inKept = SeededWorkflow.New(Guid.NewGuid(), "In kept", null, "{}", null, null, true, userId, now, kept.Id);
        var atRoot = SeededWorkflow.New(Guid.NewGuid(), "At root", null, "{}", null, null, true, userId, now, null);
        foreach (var workflow in new[] { inDoomed, inKept, atRoot })
            await db.SeedWorkflowAsync(workflow);
        await db.SaveChangesAsync();
        var before = await db.WorkflowStore().Workflows.AsNoTracking().ToDictionaryAsync(w => w.Id, w => w.Revision);
        var service = new AutomationFolderService(db, db.WorkflowStore(), WorkflowContextForTests.TransactionFor(db), _clock, NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>());

        await service.DeleteFolderAsync(userId, doomed.Id);

        var after = await db.WorkflowStore().Workflows.AsNoTracking().ToDictionaryAsync(w => w.Id, w => w.Revision);
        after[inDoomed.Id].Should().Be(before[inDoomed.Id] + 1);
        after[inKept.Id].Should().Be(before[inKept.Id]);
        after[atRoot.Id].Should().Be(before[atRoot.Id]);
    }

    [Fact]
    public async Task A_folder_delete_that_fails_on_the_host_leaves_its_workflows_where_they_were()
    {
        var db = await TestDbContextFactory.CreateAsync(
            nameof(A_folder_delete_that_fails_on_the_host_leaves_its_workflows_where_they_were));
        var connectionString = db.Database.GetConnectionString()!;

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;
        var folder = new AutomationFolder(Guid.NewGuid(), "Folder", null, null, userId, now);
        db.AutomationFolders.Add(folder);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, now, folder.Id);
        await db.SeedWorkflowAsync(workflow);
        await db.SaveChangesAsync();

        await using var faulting = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(connectionString)
            .UseTimescaleDb()
            .AddInterceptors(new ThrowOnSave())
            .Options);
        await using var workflowDb = WorkflowContextForTests.Over(connectionString);

        var service = new AutomationFolderService(
            faulting, workflowDb, new ReeveWorkflowEditorTransaction(faulting, workflowDb, new RecordingWorkflowWriteLog()), _clock, NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>());

        var delete = async () => await service.DeleteFolderAsync(userId, folder.Id);
        await delete.Should().ThrowAsync<InvalidOperationException>();

        await using var verifyWorkflow = WorkflowContextForTests.Over(connectionString);
        (await verifyWorkflow.Workflows.AsNoTracking().SingleAsync(w => w.Id == workflow.Id))
            .HostMetadata.Should().Equal(
                new Dictionary<string, string> { ["folderId"] = folder.Id.ToString("D") }, "the workflow half must roll back with the host half");

        await using var verifyHost = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(connectionString).UseTimescaleDb().Options);
        (await verifyHost.AutomationFolders.AsNoTracking().AnyAsync(f => f.Id == folder.Id))
            .Should().BeTrue();
    }

    private sealed class ThrowOnSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("injected: the host save fails");
    }
}
