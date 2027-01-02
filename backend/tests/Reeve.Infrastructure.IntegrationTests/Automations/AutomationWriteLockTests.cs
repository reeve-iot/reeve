using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class AutomationWriteLockTests
{
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero));

    private sealed record Setup(AutomationService Service, ReeveDbContext Db, Automation Automation, Workflow Workflow,
        Guid UserId, Guid TriggerId, string DbName);

    private async Task<Setup> SeedAsync(string dbName)
    {
        var db = TestDbContextFactory.Create(dbName);
        var service = ServiceOver(db);

        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, _clock.UtcNow, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflow.Id, null, true, false, userId, _clock.UtcNow);
        var trigger = new AutomationTrigger(Guid.NewGuid(), automation.Id, "Cron", """{"cronExpression":"0 12 * * *"}""", true, _clock.UtcNow);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();

        return new Setup(service, db, automation, workflow, userId, trigger.Id, dbName);
    }

    private AutomationService ServiceOver(ReeveDbContext db)
    {
        return new AutomationService(db, NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.HomeConfig>>(), WorkflowContextForTests.SharingStoreWith(db), _clock, TestTriggerConfigProtector.Instance, new TriggerStateConditionRegistry([new StateChangeStateCondition(ScopeFactoryForTests.Handing(db))]), findings: new Reeve.Infrastructure.Devices.ModelFindings.ObjectFindings(db, Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>()), events: Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), auditWriter: NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), machineRuns: NSubstitute.Substitute.For<ReeveWorkflow.Core.Hosting.IMachineRunStore>(), held: StoredViews.HeldObjects(db, WorkflowContextForTests.SharingStoreWith(db)));
    }

    [Theory]
    [InlineData("update")]
    [InlineData("remove")]
    [InlineData("folder")]
    [InlineData("save")]
    public async Task A_writer_waits_on_the_automation_row_without_holding_a_row_ranked_below_it(string writer)
    {
        var s = await SeedAsync(nameof(A_writer_waits_on_the_automation_row_without_holding_a_row_ranked_below_it) + writer);
        var folder = new AutomationFolder(Guid.NewGuid(), "Folder", null, null, s.UserId, _clock.UtcNow);
        s.Db.AutomationFolders.Add(folder);
        await s.Db.SaveChangesAsync();
        await s.Db.Database.ExecuteSqlRawAsync("UPDATE automation.automations SET \"FolderId\" = {0} WHERE \"Id\" = {1}", folder.Id, s.Automation.Id);
        await using var held = await AutomationLockProbe.HoldAsync(s.DbName, s.Automation.Id);

        var write = writer switch
        {
            "update" => s.Service.UpdateTriggerAsync(s.UserId, s.Automation.Id, s.TriggerId, new UpdateAutomationTriggerRequest("Cron", """{"cronExpression":"0 13 * * *"}""")),
            "remove" => s.Service.DeleteTriggerAsync(s.UserId, s.Automation.Id, s.TriggerId),
            "save" => s.Service.UpdateAutomationAsync(s.UserId, s.Automation.Id, new UpdateAutomationRequest("Auto", null, s.Workflow.Id, null,
                Triggers: [new UpdateAutomationTriggerItem(s.TriggerId, "Cron", """{"cronExpression":"0 13 * * *"}""")])),
            _ => new AutomationFolderService(s.Db, s.Db.WorkflowStore(), WorkflowContextForTests.TransactionFor(s.Db), _clock).DeleteFolderAsync(s.UserId, folder.Id),
        };
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, write);

        write.IsCompleted.Should().BeFalse("the automation row is held");
        if (writer == "folder")
        {
            (await AutomationLockProbe.RowIsFreeAsync(s.DbName, "automation.automation_folders", folder.Id)).Should().BeFalse("the deletion holds the folder before it waits on an automation");
        }
        else
        {
            (await AutomationLockProbe.RowIsFreeAsync(s.DbName, "automation.automation_triggers", s.TriggerId)).Should().BeTrue("a writer that already holds the automation row may need that row");
        }
        await held.ReleaseAsync();
        await write;
    }

    [Fact]
    public async Task A_save_takes_the_model_lock_before_the_automation_row()
    {
        var s = await SeedAsync(nameof(A_save_takes_the_model_lock_before_the_automation_row));
        await using var advisory = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        await using var advisoryTransaction = await advisory.Database.BeginTransactionAsync();
        await DeviceModelLock.TakeAsync(advisory, CancellationToken.None);

        var save = s.Service.UpdateAutomationAsync(s.UserId, s.Automation.Id, new UpdateAutomationRequest("Auto", null, s.Workflow.Id, null,
            Triggers: [new UpdateAutomationTriggerItem(s.TriggerId, "Cron", """{"cronExpression":"0 13 * * *"}""")]));
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, save);

        save.IsCompleted.Should().BeFalse("the model lock is held");
        (await AutomationLockProbe.RowIsFreeAsync(s.DbName, "automation.automations", s.Automation.Id))
            .Should().BeTrue("a writer waiting on an advisory lock that ranks above the row lock holds no row");
        await advisoryTransaction.CommitAsync();
        await save;
    }

    [Fact]
    public async Task Deleting_a_folder_that_holds_something_takes_the_model_lock_before_any_row()
    {
        var s = await SeedAsync(nameof(Deleting_a_folder_that_holds_something_takes_the_model_lock_before_any_row));
        var folder = new AutomationFolder(Guid.NewGuid(), "Folder", null, null, s.UserId, _clock.UtcNow);
        s.Db.AutomationFolders.Add(folder);
        await s.Db.SaveChangesAsync();
        await s.Db.Database.ExecuteSqlRawAsync("UPDATE automation.automations SET \"FolderId\" = {0} WHERE \"Id\" = {1}", folder.Id, s.Automation.Id);
        await using var advisory = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        await using var advisoryTransaction = await advisory.Database.BeginTransactionAsync();
        await DeviceModelLock.TakeAsync(advisory, CancellationToken.None);

        var delete = new AutomationFolderService(s.Db, s.Db.WorkflowStore(), WorkflowContextForTests.TransactionFor(s.Db), _clock)
            .DeleteFolderAsync(s.UserId, folder.Id);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, delete);

        delete.IsCompleted.Should().BeFalse("the model lock is held");
        (await AutomationLockProbe.RowIsFreeAsync(s.DbName, "automation.automation_folders", folder.Id)).Should().BeTrue();
        (await AutomationLockProbe.RowIsFreeAsync(s.DbName, "automation.automations", s.Automation.Id)).Should().BeTrue();
        await advisoryTransaction.CommitAsync();
        await delete;
    }

    [Fact]
    public async Task A_rename_does_not_wait_for_the_model_lock()
    {
        var s = await SeedAsync(nameof(A_rename_does_not_wait_for_the_model_lock));
        await using var advisory = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        await using var advisoryTransaction = await advisory.Database.BeginTransactionAsync();
        await DeviceModelLock.TakeAsync(advisory, CancellationToken.None);

        var rename = s.Service.UpdateAutomationAsync(s.UserId, s.Automation.Id, new UpdateAutomationRequest("Renamed", null, s.Workflow.Id, null));
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, rename);

        rename.IsCompleted.Should().BeTrue("a rename changes nothing the model lock guards");
        (await rename).Name.Should().Be("Renamed");
    }

    [Fact]
    public async Task Deleting_a_folder_leaves_an_automation_moved_out_while_it_waited_in_its_new_folder()
    {
        var s = await SeedAsync(nameof(Deleting_a_folder_leaves_an_automation_moved_out_while_it_waited_in_its_new_folder));
        var doomed = new AutomationFolder(Guid.NewGuid(), "Doomed", null, null, s.UserId, _clock.UtcNow);
        var kept = new AutomationFolder(Guid.NewGuid(), "Kept", null, null, s.UserId, _clock.UtcNow);
        s.Db.AutomationFolders.AddRange(doomed, kept);
        await s.Db.SaveChangesAsync();
        await s.Db.Database.ExecuteSqlRawAsync("UPDATE automation.automations SET \"FolderId\" = {0} WHERE \"Id\" = {1}", doomed.Id, s.Automation.Id);
        await using var move = await AutomationLockProbe.HoldAsync(s.DbName, s.Automation.Id);

        var delete = new AutomationFolderService(s.Db, s.Db.WorkflowStore(), WorkflowContextForTests.TransactionFor(s.Db), _clock)
            .DeleteFolderAsync(s.UserId, doomed.Id);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, delete);
        delete.IsCompleted.Should().BeFalse("the deletion waits for the automation row");
        await move.Context.Database.ExecuteSqlRawAsync("UPDATE automation.automations SET \"FolderId\" = {0} WHERE \"Id\" = {1}", kept.Id, s.Automation.Id);
        await move.ReleaseAsync();
        await delete;

        await using var check = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        (await check.Automations.AsNoTracking().SingleAsync(a => a.Id == s.Automation.Id)).FolderId.Should().Be(kept.Id);
    }

    [Fact]
    public async Task Deleting_a_folder_takes_an_automation_whose_move_in_was_already_under_way()
    {
        var s = await SeedAsync(nameof(Deleting_a_folder_takes_an_automation_whose_move_in_was_already_under_way));
        var doomed = new AutomationFolder(Guid.NewGuid(), "Doomed", null, null, s.UserId, _clock.UtcNow);
        s.Db.AutomationFolders.Add(doomed);
        await s.Db.SaveChangesAsync();
        await using var moverDb = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        await using var held = await AutomationLockProbe.HoldAsync(s.DbName, s.Automation.Id);

        var move = ServiceOver(moverDb).UpdateAutomationAsync(s.UserId, s.Automation.Id, new UpdateAutomationRequest("Auto", null, s.Workflow.Id, null, doomed.Id));
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, move);
        var deletedAt = _clock.UtcNow.AddHours(1);
        _clock.UtcNow = deletedAt;
        var delete = new AutomationFolderService(s.Db, s.Db.WorkflowStore(), WorkflowContextForTests.TransactionFor(s.Db), _clock)
            .DeleteFolderAsync(s.UserId, doomed.Id);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, delete, waiters: 2);
        move.IsCompleted.Should().BeFalse("the automation row is held");
        delete.IsCompleted.Should().BeFalse("the mover holds the folder");
        await held.ReleaseAsync();
        await move;
        await delete;

        await using var check = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        (await check.AutomationFolders.AsNoTracking().AnyAsync(f => f.Id == doomed.Id)).Should().BeFalse();
        var moved = await check.Automations.AsNoTracking().SingleAsync(a => a.Id == s.Automation.Id);
        moved.FolderId.Should().BeNull();
        moved.UpdatedAtUtc.Should().Be(deletedAt);
    }

    [Theory]
    [InlineData("save")]
    [InlineData("create")]
    public async Task A_move_into_a_folder_whose_deletion_is_under_way_is_refused(string writer)
    {
        var s = await SeedAsync(nameof(A_move_into_a_folder_whose_deletion_is_under_way_is_refused) + writer);
        var doomed = new AutomationFolder(Guid.NewGuid(), "Doomed", null, null, s.UserId, _clock.UtcNow);
        s.Db.AutomationFolders.Add(doomed);
        await s.Db.SaveChangesAsync();
        var member = new Automation(Guid.NewGuid(), "Member", null, s.Workflow.Id, null, true, false, s.UserId, _clock.UtcNow, doomed.Id);
        s.Db.Automations.Add(member);
        await s.Db.SaveChangesAsync();
        await using var moverDb = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        await using var held = await AutomationLockProbe.HoldAsync(s.DbName, member.Id);

        var delete = new AutomationFolderService(s.Db, s.Db.WorkflowStore(), WorkflowContextForTests.TransactionFor(s.Db), _clock)
            .DeleteFolderAsync(s.UserId, doomed.Id);
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, delete);
        var mover = ServiceOver(moverDb);
        Task move = writer == "save"
            ? mover.UpdateAutomationAsync(s.UserId, s.Automation.Id, new UpdateAutomationRequest("Auto", null, s.Workflow.Id, null, doomed.Id))
            : mover.CreateAutomationAsync(s.UserId, new CreateAutomationRequest("New", null, s.Workflow.Id, null, null, doomed.Id));
        await AutomationLockProbe.WaitUntilWaitingOnALockAsync(s.DbName, move, waiters: 2);
        delete.IsCompleted.Should().BeFalse("the member row is held");
        move.IsCompleted.Should().BeFalse("the deletion holds the folder");
        await held.ReleaseAsync();
        await delete;

        await move.Awaiting(m => m).Should().ThrowAsync<AutomationFolderNotFoundException>("the deletion had already taken the folder");
        await using var check = TestDbContextFactory.Create(s.DbName, ensureFresh: false);
        (await check.Automations.AsNoTracking().SingleAsync(a => a.Id == s.Automation.Id)).FolderId.Should().BeNull();
        (await check.Automations.AsNoTracking().AnyAsync(a => a.Name == "New")).Should().BeFalse();
    }
}
