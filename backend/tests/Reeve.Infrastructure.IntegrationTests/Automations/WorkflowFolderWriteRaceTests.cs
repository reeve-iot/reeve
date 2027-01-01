using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;
using Editor = ReeveWorkflow.Editor;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowFolderWriteRaceTests
{
    private static readonly WorkflowBlockRegistry NoBlocks = new([], [], true);
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 10, 11, 12, 0, 0, TimeSpan.Zero));

    private sealed record Setup(ReeveDbContext Db, string DbName, Guid UserId, AutomationFolder Doomed, Workflow Existing);

    private async Task<Setup> SeedAsync(string dbName, bool withMember)
    {
        var db = TestDbContextFactory.Create(dbName);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var doomed = new AutomationFolder(Guid.NewGuid(), "Doomed", null, null, userId, _clock.UtcNow);
        db.AutomationFolders.Add(doomed);
        var existing = SeededWorkflow.New(Guid.NewGuid(), "Existing", null, "{}", null, null, true, userId, _clock.UtcNow, null);
        await db.SeedWorkflowAsync(existing);
        if (withMember)
        {
            var member = new Automation(Guid.NewGuid(), "Member", null, existing.Id, null, true, false, userId, _clock.UtcNow, doomed.Id);
            db.Automations.Add(member);
        }

        await db.SaveChangesAsync();
        return new Setup(db, dbName, userId, doomed, existing);
    }

    private Task DeleteFolderAsync(Setup s) =>
        new AutomationFolderService(s.Db, s.Db.WorkflowStore(), WorkflowContextForTests.TransactionFor(s.Db), _clock)
            .DeleteFolderAsync(s.UserId, s.Doomed.Id);

    private static Task WriteAsync(Setup s, ReeveDbContext writerDb, string writer, Guid? folderId = null)
    {
        var folder = folderId ?? s.Doomed.Id;
        var editor = WorkflowContextForTests.EditorFor(writerDb, NoBlocks);
        return writer == "create"
            ? editor.CreateAsync(s.UserId, new Editor.CreateWorkflowRequest("Written", null, SeededWorkflow.StartOnly, HostMetadata: WorkflowFolderMetadata.Of(folder)))
            : editor.UpdateAsync(s.UserId, s.Existing.Id,
                new Editor.UpdateWorkflowRequest("Existing", null, SeededWorkflow.StartOnly, HostMetadata: WorkflowFolderMetadata.Of(folder), AutoPublish: false));
    }

    private static async Task<AutomationLockProbe.Held> HoldExistingWorkflowRowAsync(Setup s)
    {
        var holder = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        var transaction = await holder.Database.BeginTransactionAsync();
        var workflows = holder.WorkflowStore().Model.FindEntityType(typeof(Workflow))!;
        var table = StoreObjectIdentifier.Table(workflows.GetTableName()!, workflows.GetSchema());
        var column = workflows.FindProperty(nameof(Workflow.Id))!.GetColumnName(table);
        var name = workflows.GetSchema() is { } schema ? $"\"{schema}\".\"{workflows.GetTableName()}\"" : $"\"{workflows.GetTableName()}\"";
        var sql = $"SELECT 1 FROM {name} WHERE \"{column}\" = {{0}} FOR UPDATE";
        await holder.Database.ExecuteSqlRawAsync(sql, s.Existing.Id);
        return new AutomationLockProbe.Held(holder, transaction);
    }

    private static async Task<List<Guid?>> StoredFoldersAsync(Setup s)
    {
        await using var check = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        (await check.AutomationFolders.AsNoTracking().AnyAsync(f => f.Id == s.Doomed.Id)).Should().BeFalse("the deletion committed");
        var stored = await WorkflowContextForTests.SharingStoreWith(check).Workflows.AsNoTracking()
            .Select(w => w.HostMetadata).ToListAsync();
        return [.. stored.Select(WorkflowFolderMetadata.FolderOf)];
    }

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    public async Task A_workflow_written_into_a_folder_whose_deletion_is_under_way_is_refused(string writer)
    {
        var s = await SeedAsync(nameof(A_workflow_written_into_a_folder_whose_deletion_is_under_way_is_refused) + writer, withMember: true);
        await using var writerDb = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        var member = await s.Db.Automations.AsNoTracking().SingleAsync();
        await using var held = await AutomationLockProbe.HoldAsync(s.DbName, member.Id);

        var delete = DeleteFolderAsync(s);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, delete);
        var write = WriteAsync(s, writerDb, writer);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, write, waiters: 2);
        delete.IsCompleted.Should().BeFalse("the member automation row is held");
        write.IsCompleted.Should().BeFalse("the deletion holds the folder");
        await held.ReleaseAsync();
        await delete;

        await write.Awaiting(w => w).Should().ThrowAsync<AutomationFolderNotFoundException>("the deletion had already taken the folder");
        (await StoredFoldersAsync(s)).Should().NotBeEmpty().And.OnlyContain(folder => folder == null);
        await using var check = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        (await WorkflowContextForTests.SharingStoreWith(check).Workflows.AsNoTracking().AnyAsync(w => w.Name == "Written"))
            .Should().BeFalse("a refused create leaves no row");
    }

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    public async Task A_folder_deletion_waits_for_a_workflow_write_that_took_the_folder_first(string writer)
    {
        var s = await SeedAsync(nameof(A_folder_deletion_waits_for_a_workflow_write_that_took_the_folder_first) + writer, withMember: false);
        await using var writerDb = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        await using var writeTransaction = await writerDb.Database.BeginTransactionAsync();
        await WriteAsync(s, writerDb, writer);

        var delete = DeleteFolderAsync(s);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, delete);
        delete.IsCompleted.Should().BeFalse("the write holds the folder until it commits");
        await writeTransaction.CommitAsync();
        await delete;

        var folders = await StoredFoldersAsync(s);
        folders.Should().HaveCount(writer == "create" ? 2 : 1).And.NotBeEmpty().And.OnlyContain(folder => folder == null,
            "the deletion read the written workflow under the lock and moved it to the root");
    }

    [Fact]
    public async Task A_folder_deletion_waits_for_an_update_whose_own_transaction_took_the_folder_first()
    {
        var s = await SeedAsync(nameof(A_folder_deletion_waits_for_an_update_whose_own_transaction_took_the_folder_first), withMember: false);
        await using var writerDb = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        await using var held = await HoldExistingWorkflowRowAsync(s);

        var write = WriteAsync(s, writerDb, "update");
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, write);
        var delete = DeleteFolderAsync(s);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, delete, waiters: 2);
        write.IsCompleted.Should().BeFalse("the workflow row is held");
        delete.IsCompleted.Should().BeFalse("the write holds the folder key share on its own connection");
        await held.ReleaseAsync();
        await write;
        await delete;

        (await StoredFoldersAsync(s)).Should().NotBeEmpty().And.OnlyContain(folder => folder == null);
    }

    [Fact]
    public async Task A_workflow_moved_to_another_folder_while_its_folder_is_deleted_keeps_the_new_folder()
    {
        var s = await SeedAsync(nameof(A_workflow_moved_to_another_folder_while_its_folder_is_deleted_keeps_the_new_folder), withMember: false);
        var kept = new AutomationFolder(Guid.NewGuid(), "Kept", null, null, s.UserId, _clock.UtcNow);
        s.Db.AutomationFolders.Add(kept);
        await s.Db.SaveChangesAsync();
        await s.Db.WorkflowStore().ArrangeByHandAsync(() => s.Db.WorkflowStore().Database.ExecuteSqlAsync(
            $"UPDATE automation.workflows SET host_metadata = jsonb_build_object('folderId', {s.Doomed.Id.ToString("D")}) WHERE id = {s.Existing.Id}"));
        await using var writerDb = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        await using var held = await HoldExistingWorkflowRowAsync(s);

        var move = WriteAsync(s, writerDb, "update", kept.Id);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, move);
        var delete = DeleteFolderAsync(s);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, delete, waiters: 2);
        await held.ReleaseAsync();
        await move;
        await delete;

        (await StoredFoldersAsync(s)).Should().ContainSingle().Which.Should().Be(kept.Id, "the deletion re-checks the folder after waiting on the row");
    }
}
