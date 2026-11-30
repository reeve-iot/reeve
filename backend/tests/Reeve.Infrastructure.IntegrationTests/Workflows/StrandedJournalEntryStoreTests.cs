using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Reeve.Application.Workflows;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows;
using Xunit;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Workflows;

[Collection("InfrastructureIntegration")]
public sealed class StrandedJournalEntryStoreTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static DateTimeOffset LongEnoughAgo => Now.AddHours(-2);

    private static (IServiceScopeFactory scopeFactory, ReeveDbContext seedDb) WireScope(string dbName)
    {
        var seedDb = TestDbContextFactory.Create(dbName);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(_ =>
        {
            var scopedDb = TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false);
            var provider = Substitute.For<IServiceProvider>();
            WorkflowContextForTests.ServedBy(provider, scopedDb);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            scope.When(s => s.Dispose()).Do(_ => scopedDb.Dispose());
            return scope;
        });
        return (scopeFactory, seedDb);
    }

    private static async Task<Workflow> SeedWorkflowAsync(ReeveDbContext db)
    {
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var def = System.Text.Json.JsonSerializer.Serialize(new
        {
            nodes = new object[] { new { id = "__workflow_input__", blockTypeId = "WorkflowInput" } },
            edges = Array.Empty<object>()
        });
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Stranded", null, def, null, null, true, userId, Now.AddDays(-1));
        await db.SeedWorkflowAsync(workflow);
        return workflow;
    }

    private static Guid SeedOpenEntry(ReeveDbContext db, Workflow workflow)
    {
        var log = new WorkflowExecutionLog(
            Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Running, LongEnoughAgo);
        db.WorkflowStore().WorkflowExecutionLogs.Add(log);
        return log.Id;
    }

    private static Guid SeedRowNaming(
        ReeveDbContext db, Workflow workflow, Guid? entryId, string status,
        Guid? statePointsAt = null, string? failureReason = null, DateTimeOffset? completedAt = null)
    {
        var executionId = Guid.NewGuid();
        var variables = entryId is null
            ? "{}"
            : Checkpoint("{}", "root/Script", entryId.Value, statePointsAt ?? executionId);

        return SeedRowWithVariables(db, workflow, variables, status, failureReason, completedAt, executionId);
    }

    private static Guid SeedRowWithVariables(
        ReeveDbContext db, Workflow workflow, string variables, string status,
        string? failureReason = null, DateTimeOffset? completedAt = null, Guid? executionId = null)
    {
        var id = executionId ?? Guid.NewGuid();
        var completed = completedAt ?? LongEnoughAgo;
        db.Database.ExecuteSql($"""
            INSERT INTO automation.workflow_executions_state
                (execution_id, workflow_id, workflow_version, status, current_block_path, variables_json,
                 owned_by_replica_id, last_transition_utc, started_at_utc, completed_at_utc, failure_reason, version)
            VALUES ({id}, {workflow.Id}, 1, {status}, 'root/Script', {variables}::jsonb,
                    NULL, {LongEnoughAgo}, {LongEnoughAgo}, {completed}, {failureReason}, 1)
            """);
        return id;
    }

    private static StrandedJournalEntryStore NewStore(
        IServiceScopeFactory scopeFactory, int commandTimeoutSeconds = 30) =>
        new(scopeFactory, Options.Create(new PostgresOptions { CommandTimeoutSeconds = commandTimeoutSeconds }));

    private static Task<IReadOnlyList<StrandedJournalEntry>> FindAsync(IServiceScopeFactory scopeFactory)
        => NewStore(scopeFactory).FindStrandedAsync(Now.AddHours(-1), 100);

    [Fact]
    public async Task An_open_entry_over_an_ended_row_is_found_with_that_row_s_ending()
    {
        var (scopeFactory, db) = WireScope(nameof(An_open_entry_over_an_ended_row_is_found_with_that_row_s_ending));
        var workflow = await SeedWorkflowAsync(db);
        var entryId = SeedOpenEntry(db, workflow);
        await db.SaveBothAsync();
        var executionId = SeedRowNaming(db, workflow, entryId, "Failed", failureReason: "resume_failed");

        var found = await FindAsync(scopeFactory);

        found.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            EntryId = entryId,
            ExecutionId = executionId,
            StateStatus = WorkflowExecutionStateStatus.Failed,
            FailureReason = "resume_failed",
        });
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Running")]
    [InlineData("Waiting")]
    [InlineData("Sleeping")]
    [InlineData("Suspended")]
    public async Task An_entry_whose_row_is_still_live_is_left_alone(string status)
    {
        var (scopeFactory, db) = WireScope($"{nameof(An_entry_whose_row_is_still_live_is_left_alone)}_{status}");
        var workflow = await SeedWorkflowAsync(db);
        var entryId = SeedOpenEntry(db, workflow);
        await db.SaveBothAsync();
        SeedRowNaming(db, workflow, entryId, status);

        (await FindAsync(scopeFactory)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_a_live_row_still_names_is_left_alone_even_though_an_ended_row_names_it_too()
    {
        var (scopeFactory, db) = WireScope(nameof(An_entry_a_live_row_still_names_is_left_alone_even_though_an_ended_row_names_it_too));
        var workflow = await SeedWorkflowAsync(db);
        var entryId = SeedOpenEntry(db, workflow);
        await db.SaveBothAsync();
        SeedRowNaming(db, workflow, entryId, "Failed");
        SeedRowNaming(db, workflow, entryId, "Running");

        (await FindAsync(scopeFactory)).Should().BeEmpty(
            "the run is still going under this entry, whatever the row it was handed over from says");
    }

    [Fact]
    public async Task A_live_row_that_only_looks_like_it_names_the_entry_still_holds_the_close_back()
    {
        var (scopeFactory, db) = WireScope(nameof(A_live_row_that_only_looks_like_it_names_the_entry_still_holds_the_close_back));
        var workflow = await SeedWorkflowAsync(db);
        var entryId = SeedOpenEntry(db, workflow);
        await db.SaveBothAsync();
        SeedRowNaming(db, workflow, entryId, "Failed");

        var lookalike = System.Text.Json.JsonSerializer.Serialize(new { JournalExecutionId = entryId });
        SeedRowWithVariables(db, workflow, lookalike, "Running");

        (await FindAsync(scopeFactory)).Should().BeEmpty(
            "whatever wrote that row, this pass cannot tell it is not a run still going under this entry");
    }

    [Fact]
    public async Task An_entry_that_is_already_closed_is_not_found()
    {
        var (scopeFactory, db) = WireScope(nameof(An_entry_that_is_already_closed_is_not_found));
        var workflow = await SeedWorkflowAsync(db);
        var log = new WorkflowExecutionLog(
            Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Running, LongEnoughAgo);
        log.Complete(WorkflowExecutionStatus.Succeeded, LongEnoughAgo);
        db.WorkflowStore().WorkflowExecutionLogs.Add(log);
        await db.SaveBothAsync();
        SeedRowNaming(db, workflow, log.Id, "Completed");

        (await FindAsync(scopeFactory)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_row_whose_checkpoint_names_another_row_does_not_close_that_entry()
    {
        var (scopeFactory, db) = WireScope(nameof(A_row_whose_checkpoint_names_another_row_does_not_close_that_entry));
        var workflow = await SeedWorkflowAsync(db);
        var entryId = SeedOpenEntry(db, workflow);
        await db.SaveBothAsync();
        SeedRowNaming(db, workflow, entryId, "Failed", statePointsAt: Guid.NewGuid());

        (await FindAsync(scopeFactory)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_row_whose_variables_are_not_a_checkpoint_names_no_entry()
    {
        var (scopeFactory, db) = WireScope(nameof(A_row_whose_variables_are_not_a_checkpoint_names_no_entry));
        var workflow = await SeedWorkflowAsync(db);
        var entryId = SeedOpenEntry(db, workflow);
        await db.SaveBothAsync();

        var executionId = Guid.NewGuid();
        var lookalike = System.Text.Json.JsonSerializer.Serialize(new
        {
            JournalExecutionId = entryId,
            ExecutionStateId = executionId,
            NodeInFlight = "root/Script",
            PreviousOutputsJson = "{}",
        });
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO automation.workflow_executions_state
                (execution_id, workflow_id, workflow_version, status, current_block_path, variables_json,
                 owned_by_replica_id, last_transition_utc, started_at_utc, version)
            VALUES ({executionId}, {workflow.Id}, 1, 'Failed', 'root/Script', {lookalike}::jsonb,
                    NULL, {LongEnoughAgo}, {LongEnoughAgo}, 1)
            """);

        (await FindAsync(scopeFactory)).Should().BeEmpty("no CheckpointFormat, so this is not a checkpoint");
    }

    [Fact]
    public async Task An_entry_opened_inside_the_grace_period_is_left_for_the_next_pass()
    {
        var (scopeFactory, db) = WireScope(nameof(An_entry_opened_inside_the_grace_period_is_left_for_the_next_pass));
        var workflow = await SeedWorkflowAsync(db);
        var log = new WorkflowExecutionLog(
            Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Running, Now.AddMinutes(-1));
        db.WorkflowStore().WorkflowExecutionLogs.Add(log);
        await db.SaveBothAsync();
        SeedRowNaming(db, workflow, log.Id, "Failed");

        (await FindAsync(scopeFactory)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_batch_is_bounded_and_takes_the_longest_open_entries_first()
    {
        var (scopeFactory, db) = WireScope(nameof(The_batch_is_bounded_and_takes_the_longest_open_entries_first));
        var workflow = await SeedWorkflowAsync(db);
        var oldest = new WorkflowExecutionLog(
            Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Running, Now.AddDays(-9));
        var newer = new WorkflowExecutionLog(
            Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Running, Now.AddDays(-2));
        db.WorkflowStore().WorkflowExecutionLogs.AddRange(oldest, newer);
        await db.SaveBothAsync();
        SeedRowNaming(db, workflow, oldest.Id, "Failed");
        SeedRowNaming(db, workflow, newer.Id, "Failed");

        var found = await NewStore(scopeFactory).FindStrandedAsync(Now.AddHours(-1), maxBatch: 1);

        found.Should().ContainSingle().Which.EntryId.Should().Be(oldest.Id);
    }

    [Fact]
    public async Task Two_ended_rows_over_one_entry_give_one_result_and_it_is_the_row_that_ended_last()
    {
        var (scopeFactory, db) = WireScope(nameof(Two_ended_rows_over_one_entry_give_one_result_and_it_is_the_row_that_ended_last));
        var workflow = await SeedWorkflowAsync(db);
        var entryId = SeedOpenEntry(db, workflow);
        await db.SaveBothAsync();
        SeedRowNaming(db, workflow, entryId, "Failed", failureReason: "first", completedAt: Now.AddHours(-5));
        var last = SeedRowNaming(db, workflow, entryId, "Cancelled", failureReason: "last", completedAt: Now.AddHours(-2));

        var found = await FindAsync(scopeFactory);

        found.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            ExecutionId = last,
            StateStatus = WorkflowExecutionStateStatus.Cancelled,
            FailureReason = "last",
        });
    }

    private static Dictionary<string, object?> CompleteCheckpoint(Guid entryId, Guid executionId) => new()
    {
        ["CheckpointFormat"] = WorkflowRunCheckpoint.Format,
        ["JournalExecutionId"] = entryId,
        ["ExecutionStateId"] = executionId,
        ["NodeInFlight"] = "root/Script",
        ["PreviousOutputsJson"] = "{}",
    };

    [Fact]
    public async Task A_checkpoint_carrying_every_key_it_must_names_its_entry()
    {
        var (scopeFactory, db) = WireScope(nameof(A_checkpoint_carrying_every_key_it_must_names_its_entry));
        var workflow = await SeedWorkflowAsync(db);
        var entryId = SeedOpenEntry(db, workflow);
        await db.SaveBothAsync();

        var executionId = Guid.NewGuid();
        SeedRowWithVariables(
            db, workflow, System.Text.Json.JsonSerializer.Serialize(CompleteCheckpoint(entryId, executionId)), "Failed", executionId: executionId);

        (await FindAsync(scopeFactory)).Should().ContainSingle().Which.EntryId.Should().Be(entryId);
    }

    [Theory]
    [InlineData("NodeInFlight")]
    [InlineData("PreviousOutputsJson")]
    public async Task A_checkpoint_short_of_a_key_it_must_carry_names_no_entry(string missing)
    {
        var (scopeFactory, db) = WireScope($"{nameof(A_checkpoint_short_of_a_key_it_must_carry_names_no_entry)}_{missing}");
        var workflow = await SeedWorkflowAsync(db);
        var entryId = SeedOpenEntry(db, workflow);
        await db.SaveBothAsync();

        var executionId = Guid.NewGuid();
        var keys = CompleteCheckpoint(entryId, executionId);
        keys.Remove(missing);
        SeedRowWithVariables(
            db, workflow, System.Text.Json.JsonSerializer.Serialize(keys), "Failed", executionId: executionId);

        (await FindAsync(scopeFactory)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("NodeInFlight")]
    [InlineData("PreviousOutputsJson")]
    public async Task A_checkpoint_key_that_is_JSON_null_counts_as_missing(string nulled)
    {
        var (scopeFactory, db) = WireScope($"{nameof(A_checkpoint_key_that_is_JSON_null_counts_as_missing)}_{nulled}");
        var workflow = await SeedWorkflowAsync(db);
        var entryId = SeedOpenEntry(db, workflow);
        await db.SaveBothAsync();

        var executionId = Guid.NewGuid();
        var keys = CompleteCheckpoint(entryId, executionId);
        keys[nulled] = null;
        SeedRowWithVariables(
            db, workflow, System.Text.Json.JsonSerializer.Serialize(keys), "Failed", executionId: executionId);

        (await FindAsync(scopeFactory)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_no_row_names_does_not_take_a_place_in_the_batch()
    {
        var (scopeFactory, db) = WireScope(nameof(An_entry_no_row_names_does_not_take_a_place_in_the_batch));
        var workflow = await SeedWorkflowAsync(db);
        var unclosable = new WorkflowExecutionLog(
            Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Running, Now.AddDays(-200));
        var stranded = new WorkflowExecutionLog(
            Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Running, Now.AddDays(-2));
        db.WorkflowStore().WorkflowExecutionLogs.AddRange(unclosable, stranded);
        await db.SaveBothAsync();
        SeedRowNaming(db, workflow, stranded.Id, "Failed");

        var found = await NewStore(scopeFactory).FindStrandedAsync(Now.AddHours(-1), maxBatch: 1);

        found.Should().ContainSingle().Which.EntryId.Should().Be(
            stranded.Id, "the older entry has no row to be closed off and never will have");
    }

    [Fact]
    public async Task An_entry_whose_only_row_is_live_does_not_take_a_place_in_the_batch()
    {
        var (scopeFactory, db) = WireScope(nameof(An_entry_whose_only_row_is_live_does_not_take_a_place_in_the_batch));
        var workflow = await SeedWorkflowAsync(db);
        var live = new WorkflowExecutionLog(
            Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Running, Now.AddDays(-9));
        var stranded = new WorkflowExecutionLog(
            Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Running, Now.AddDays(-2));
        db.WorkflowStore().WorkflowExecutionLogs.AddRange(live, stranded);
        await db.SaveBothAsync();
        SeedRowNaming(db, workflow, live.Id, "Sleeping");
        SeedRowNaming(db, workflow, stranded.Id, "Failed");

        var found = await NewStore(scopeFactory).FindStrandedAsync(Now.AddHours(-1), maxBatch: 1);

        found.Should().ContainSingle().Which.EntryId.Should().Be(stranded.Id);
    }

    [Fact]
    public async Task A_row_that_has_only_just_ended_is_left_for_the_next_pass()
    {
        var (scopeFactory, db) = WireScope(nameof(A_row_that_has_only_just_ended_is_left_for_the_next_pass));
        var workflow = await SeedWorkflowAsync(db);
        var log = new WorkflowExecutionLog(
            Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Running, Now.AddHours(-4));
        db.WorkflowStore().WorkflowExecutionLogs.Add(log);
        await db.SaveBothAsync();
        SeedRowNaming(db, workflow, log.Id, "Failed", completedAt: Now.AddSeconds(-5));

        (await FindAsync(scopeFactory)).Should().BeEmpty(
            "the run's own close may still be in flight, and it knows more than this pass does");
    }

    [Fact]
    public async Task An_entry_one_of_whose_rows_has_only_just_ended_is_left_whole_for_the_next_pass()
    {
        var (scopeFactory, db) = WireScope(nameof(An_entry_one_of_whose_rows_has_only_just_ended_is_left_whole_for_the_next_pass));
        var workflow = await SeedWorkflowAsync(db);
        var entryId = SeedOpenEntry(db, workflow);
        await db.SaveBothAsync();
        SeedRowNaming(db, workflow, entryId, "Cancelled", failureReason: "replayed", completedAt: Now.AddHours(-5));
        SeedRowNaming(db, workflow, entryId, "Failed", failureReason: "the real ending", completedAt: Now.AddSeconds(-5));

        (await FindAsync(scopeFactory)).Should().BeEmpty(
            "the row that ended last is still inside its grace, and the older one is not this entry's ending");
    }

    [Fact]
    public async Task Two_unstamped_rows_over_one_entry_still_give_the_one_that_ended_last()
    {
        var (scopeFactory, db) = WireScope(nameof(Two_unstamped_rows_over_one_entry_still_give_the_one_that_ended_last));
        var workflow = await SeedWorkflowAsync(db);
        var entryId = SeedOpenEntry(db, workflow);
        await db.SaveBothAsync();
        var first = SeedRowNaming(db, workflow, entryId, "Failed", failureReason: "first");
        var last = SeedRowNaming(db, workflow, entryId, "Cancelled", failureReason: "last");
        await db.Database.ExecuteSqlAsync($"""
            UPDATE automation.workflow_executions_state SET completed_at_utc = NULL,
                   last_transition_utc = CASE WHEN execution_id = {last} THEN {Now.AddHours(-2)}
                                                                         ELSE {Now.AddHours(-9)} END
            WHERE execution_id IN ({first}, {last})
            """);

        var found = await FindAsync(scopeFactory);

        found.Should().ContainSingle().Which.Should().BeEquivalentTo(new { ExecutionId = last, FailureReason = "last" });
    }

    [Fact]
    public void The_terminal_set_this_query_is_built_from_is_still_the_package_s()
    {
        ReeveWorkflow.History.WorkflowExecutionHistoryRetentionService.TerminalStateStatuses
            .Should().Equal("Completed", "Failed", "Cancelled");
    }

    [Fact]
    public async Task A_row_that_ended_without_a_stamp_ages_on_its_last_transition()
    {
        var (scopeFactory, db) = WireScope(nameof(A_row_that_ended_without_a_stamp_ages_on_its_last_transition));
        var workflow = await SeedWorkflowAsync(db);
        var entryId = SeedOpenEntry(db, workflow);
        await db.SaveBothAsync();
        var executionId = SeedRowNaming(db, workflow, entryId, "Failed");
        await db.Database.ExecuteSqlAsync($"""
            UPDATE automation.workflow_executions_state
            SET completed_at_utc = NULL, last_transition_utc = {Now.AddSeconds(-5)}
            WHERE execution_id = {executionId}
            """);

        (await FindAsync(scopeFactory)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_configured_command_timeout_reaches_the_raw_command()
    {
        const string dbName = nameof(The_configured_command_timeout_reaches_the_raw_command);
        var (scopeFactory, db) = WireScope(dbName);
        var workflow = await SeedWorkflowAsync(db);
        var entryId = SeedOpenEntry(db, workflow);
        await db.SaveBothAsync();
        SeedRowNaming(db, workflow, entryId, "Failed");

        await using var blocker = new NpgsqlConnection(TestDbContextFactory.ConnectionStringForTestDatabase(dbName));
        await blocker.OpenAsync();
        await using var holding = await blocker.BeginTransactionAsync();
        await using (var takeLock = blocker.CreateCommand())
        {
            takeLock.CommandText = "LOCK TABLE automation.workflow_execution_logs IN ACCESS EXCLUSIVE MODE;";
            await takeLock.ExecuteNonQueryAsync();
        }

        var store = NewStore(scopeFactory, commandTimeoutSeconds: 1);
        var waited = Stopwatch.StartNew();
        var act = async () => await store.FindStrandedAsync(Now.AddHours(-1), 100);

        await act.Should().ThrowAsync<Exception>("the read cannot get past the lock");
        waited.Stop();
        await holding.RollbackAsync();

        waited.Elapsed.Should().BeLessThan(
            TimeSpan.FromSeconds(20),
            "the configured second has to be the command's own, not a default it inherited from the connection");
    }

    [Fact]
    public async Task The_age_reported_is_the_entry_s_own()
    {
        var (scopeFactory, db) = WireScope(nameof(The_age_reported_is_the_entry_s_own));
        var workflow = await SeedWorkflowAsync(db);
        var openedAt = Now.AddDays(-11);
        var log = new WorkflowExecutionLog(
            Guid.NewGuid(), null, workflow.Id, workflow.CurrentVersionId!.Value,
            null, WorkflowExecutionStatus.Running, openedAt);
        db.WorkflowStore().WorkflowExecutionLogs.Add(log);
        await db.SaveBothAsync();
        SeedRowNaming(db, workflow, log.Id, "Failed");

        var found = await FindAsync(scopeFactory);

        found.Should().ContainSingle().Which.OpenedAtUtc.Should().BeCloseTo(openedAt, TimeSpan.FromSeconds(1));
    }

    private static string Checkpoint(string previousOutputsJson, string nodeInFlight, Guid journalExecutionId, Guid stateExecutionId) =>
        System.Text.Json.JsonSerializer.Serialize(new WorkflowSuspensionStatePayload
        {
            VariablesJson = "{}",
            CheckpointFormat = WorkflowRunCheckpoint.Format,
            PreviousOutputsJson = previousOutputsJson,
            TriggerEnvelopeJson = "{}",
            ExecutionStateId = stateExecutionId,
            JournalExecutionId = journalExecutionId,
            NodeInFlight = nodeInFlight,
            WriteMode = nameof(RunStateWriteMode.EveryBlock),
            ContainerInFlightRepeatsWhole = true,
        }, ReeveWorkflow.Core.Model.WorkflowGraphHelpers.JsonOptions);
}
