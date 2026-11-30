using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.History;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowExecutionHistoryRetentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Cutoff = Now.AddDays(-90);

    [Fact]
    public async Task Only_finished_runs_older_than_the_cutoff_are_candidates()
    {
        var expiredSucceeded = Guid.NewGuid();
        var expiredTimedOut = Guid.NewGuid();
        var recentSucceeded = Guid.NewGuid();
        var oldRunning = Guid.NewGuid();

        await using var db = await TestDbContextFactory.CreateAsync();
        var workflow = await SeedWorkflowAsync(db);
        db.WorkflowStore().WorkflowExecutionLogs.AddRange(
            Run(expiredSucceeded, workflow, WorkflowExecutionStatus.Succeeded, Cutoff.AddDays(-10), Cutoff.AddDays(-10)),
            Run(expiredTimedOut, workflow, WorkflowExecutionStatus.TimedOut, Cutoff.AddDays(-3), Cutoff.AddDays(-3)),
            Run(recentSucceeded, workflow, WorkflowExecutionStatus.Succeeded, Cutoff.AddDays(1), Cutoff.AddDays(1)),
            Run(oldRunning, workflow, WorkflowExecutionStatus.Running, Cutoff.AddYears(-1), null));
        await db.SaveBothAsync();

        var candidates = await WorkflowExecutionHistoryRetentionService
            .SelectExpiredExecutionLogIdsAsync(WorkflowContextForTests.SharingStoreWith(db), Cutoff, 100, CancellationToken.None);

        candidates.Should().BeEquivalentTo([expiredSucceeded, expiredTimedOut]);
        candidates.Should().NotContain(oldRunning,
            "an unfinished run is live engine state — deleting it would strand the engine mid-execution");
    }

    [Fact]
    public async Task A_terminal_run_that_never_got_a_completion_stamp_still_ages_out()
    {
        var noStamp = Guid.NewGuid();

        await using var db = await TestDbContextFactory.CreateAsync();
        var workflow = await SeedWorkflowAsync(db);
        db.WorkflowStore().WorkflowExecutionLogs.Add(
            Run(noStamp, workflow, WorkflowExecutionStatus.Failed, Cutoff.AddDays(-5), completedAt: null));
        await db.SaveBothAsync();

        var candidates = await WorkflowExecutionHistoryRetentionService
            .SelectExpiredExecutionLogIdsAsync(WorkflowContextForTests.SharingStoreWith(db), Cutoff, 100, CancellationToken.None);

        candidates.Should().ContainSingle().Which.Should().Be(noStamp);
    }

    [Fact]
    public async Task Candidates_come_back_oldest_first_and_are_capped_by_the_batch_size()
    {
        var oldest = Guid.NewGuid();
        var middle = Guid.NewGuid();
        var newest = Guid.NewGuid();

        await using var db = await TestDbContextFactory.CreateAsync();
        var workflow = await SeedWorkflowAsync(db);
        db.WorkflowStore().WorkflowExecutionLogs.AddRange(
            Run(newest, workflow, WorkflowExecutionStatus.Succeeded, Cutoff.AddDays(-1), Cutoff.AddDays(-1)),
            Run(oldest, workflow, WorkflowExecutionStatus.Succeeded, Cutoff.AddDays(-30), Cutoff.AddDays(-30)),
            Run(middle, workflow, WorkflowExecutionStatus.Succeeded, Cutoff.AddDays(-10), Cutoff.AddDays(-10)));
        await db.SaveBothAsync();

        var candidates = await WorkflowExecutionHistoryRetentionService
            .SelectExpiredExecutionLogIdsAsync(WorkflowContextForTests.SharingStoreWith(db), Cutoff, 2, CancellationToken.None);

        candidates.Should().Equal(oldest, middle);
    }

    [Fact]
    public async Task Only_terminal_execution_state_rows_are_candidates()
    {
        var completed = Guid.NewGuid();
        var suspended = Guid.NewGuid();
        var sleeping = Guid.NewGuid();
        var aged = Cutoff.AddDays(-5);

        await using var db = await TestDbContextFactory.CreateAsync();
        var workflow = await SeedWorkflowAsync(db);
        var workflowId = workflow.Id;
        db.WorkflowStore().WorkflowExecutionStates.AddRange(
            new WorkflowExecutionState(completed, workflowId, 1, "Completed", "{}", "manual", null, aged),
            new WorkflowExecutionState(suspended, workflowId, 1, "Suspended", "{}", "manual", null, aged),
            new WorkflowExecutionState(sleeping, workflowId, 1, "Sleeping", "{}", "manual", null, aged));
        await db.SaveBothAsync();

        var candidates = await WorkflowExecutionHistoryRetentionService
            .SelectExpiredExecutionStateIdsAsync(WorkflowContextForTests.SharingStoreWith(db), Cutoff, 100, CancellationToken.None);

        candidates.Should().ContainSingle().Which.Should().Be(completed);
    }

    private static async Task<Workflow> SeedWorkflowAsync(ReeveDbContext db)
    {
        var ownerId = Guid.NewGuid();
        await db.SeedUserAsync(ownerId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Retention", null, "{}", null, null, true, ownerId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        return workflow;
    }

    private static WorkflowExecutionLog Run(
        Guid id, Workflow workflow, WorkflowExecutionStatus status, DateTimeOffset startedAt, DateTimeOffset? completedAt)
    {
        var log = new WorkflowExecutionLog(
            id, null, workflow.Id, workflow.CurrentVersionId!.Value, null, status, startedAt);
        if (completedAt is not null)
        {
            log.Complete(status, completedAt.Value);
        }

        return log;
    }
}
