using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Workflows;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows;
using Xunit;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Workflows;

[Collection("InfrastructureIntegration")]
public sealed class WorkflowExecutionStateStoreTests
{
    private static WorkflowExecutionStateStore NewStore(IServiceScopeFactory scopeFactory)
        => new(scopeFactory, Substitute.For<ILogger<WorkflowExecutionStateStore>>());

    private static (IServiceScopeFactory scopeFactory, ReeveDbContext seedDb) WireScope(
        string dbName, Reeve.Application.Auditing.IAuditWriter? auditWriter = null,
        IEnumerable<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>? interceptors = null)
    {
        var seedDb = TestDbContextFactory.Create(dbName);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(_ =>
        {
            var scopedDb = TestDbContextFactory.Create(dbName, ensureFresh: false, ensureCreated: false);

            var provider = Substitute.For<IServiceProvider>();
            WorkflowContextForTests.ServedBy(provider, scopedDb, [.. interceptors ?? []]);
            provider.GetService(typeof(Reeve.Application.Auditing.IAuditWriter))
                .Returns(auditWriter ?? Substitute.For<Reeve.Application.Auditing.IAuditWriter>());

            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            scope.When(s => s.Dispose()).Do(_ => scopedDb.Dispose());
            return scope;
        });

        return (scopeFactory, seedDb);
    }

    private static async Task<Guid> SeedWorkflowAsync(ReeveDbContext db)
    {
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var now = DateTimeOffset.UtcNow;
        var def = System.Text.Json.JsonSerializer.Serialize(new
        {
            nodes = new object[] { new { id = "__workflow_input__", blockTypeId = "WorkflowInput" } },
            edges = Array.Empty<object>()
        });
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "StateStore", null, def, null, null, true, userId, now);
        db.WorkflowStore().Workflows.Add(workflow);
        await db.SaveBothAsync();
        return workflow.Id;
    }

    [Fact]
    public async Task A_checkpoint_survives_the_store_and_the_jsonb_column_it_lands_in()
    {
        var (scopeFactory, db) = WireScope(nameof(A_checkpoint_survives_the_store_and_the_jsonb_column_it_lands_in));
        var workflowId = await SeedWorkflowAsync(db);
        IWorkflowRunStateStore store = NewStore(scopeFactory);

        var executionId = await store.BeginAsync(new WorkflowRunStateBegin
        {
            WorkflowId = workflowId,
            WorkflowVersion = 1,
            VariablesJson = "{}",
            TriggerSource = "manual",
            OwnedByReplicaId = "replica-1"
        }, CancellationToken.None);

        var journalExecutionId = Guid.NewGuid();
        var checkpoint = Checkpoint("""{"n1":{"result":"hello","count":3}}""", "n2", journalExecutionId, executionId);

        WorkflowRunCheckpoint.Read(checkpoint).Should().NotBeNull(
            "the payload has to be a checkpoint before the store is asked to keep one");

        (await store.TransitionAsync(new WorkflowRunStateTransition
        {
            ExecutionId = executionId,
            FromStatus = WorkflowRunStateStatus.Running,
            ToStatus = WorkflowRunStateStatus.Running,
            CurrentBlockPath = "n2",
            VariablesJson = checkpoint,
            OwnedByReplicaId = "replica-1"
        }, CancellationToken.None)).Should().BeTrue();

        var row = await store.GetAsync(executionId, CancellationToken.None);
        row.Should().NotBeNull();

        var read = WorkflowRunCheckpoint.Read(row!.VariablesJson);
        read.Should().NotBeNull(
            "a row whose payload no longer reads as a checkpoint is a run a recovery replays from the start");
        read!.NodeInFlight.Should().Be("n2", "this is the block a re-entry would ask about");
        read.JournalExecutionId.Should().Be(journalExecutionId, "and the entry it would write into");
        read.ExecutionStateId.Should().Be(executionId,
            "a checkpoint naming another row is not this row's to re-enter");

        WorkflowRunCheckpoint.Variables(row.VariablesJson)
            .Should().NotBeEmpty("an empty scope would make every assertion below vacuous")
            .And.BeEquivalentTo(WorkflowRunCheckpoint.Variables(checkpoint));
    }

    [Fact]
    public async Task BeginAsync_CreatesRunningRow_WithStartedAtSet()
    {
        var (scopeFactory, db) = WireScope(nameof(BeginAsync_CreatesRunningRow_WithStartedAtSet));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);

        var executionId = await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-1");

        var row = await store.GetByIdAsync(executionId);
        row.Should().NotBeNull();
        row!.Status.Should().Be(WorkflowExecutionStateStatus.Running);
        row.StartedAtUtc.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30));
        row.WorkflowId.Should().Be(workflowId);
    }

    [Fact]
    public async Task The_live_children_of_a_run_are_listed_by_the_parent_they_name_and_ended_ones_are_not()
    {
        var (scopeFactory, db) = WireScope(nameof(The_live_children_of_a_run_are_listed_by_the_parent_they_name_and_ended_ones_are_not));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        var parent = Guid.NewGuid();
        var live = await store.BeginAsync(workflowId, 1, "{}", null, null, parentExecutionId: parent);
        var ended = await store.BeginAsync(workflowId, 1, "{}", null, null, parentExecutionId: parent);
        await store.CompleteAsync(ended, WorkflowExecutionStateStatus.Completed);
        await store.BeginAsync(workflowId, 1, "{}", null, null, parentExecutionId: Guid.NewGuid());
        await store.BeginAsync(workflowId, 1, "{}", null, null);

        var children = await store.ListChildrenAsync([parent], Reeve.Infrastructure.Workflows.WorkflowRunCanceller.LiveStatuses);

        children.Should().Equal(live);
    }

    [Fact]
    public async Task CompleteAsync_SetsCompletedStatus_WithCompletedAtUtc()
    {
        var (scopeFactory, db) = WireScope(nameof(CompleteAsync_SetsCompletedStatus_WithCompletedAtUtc));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        var executionId = await store.BeginAsync(workflowId, 1, "{}", null, null);

        await store.CompleteAsync(executionId, WorkflowExecutionStateStatus.Completed);

        var row = await store.GetByIdAsync(executionId);
        row!.Status.Should().Be(WorkflowExecutionStateStatus.Completed);
        row.CompletedAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task CasTransition_100ConcurrentCalls_ExactlyOneWins()
    {
        var (scopeFactory, db) = WireScope(nameof(CasTransition_100ConcurrentCalls_ExactlyOneWins));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        var executionId = await store.BeginAsync(workflowId, 1, "{}", null, "replica-test");

        var successCount = 0;
        var mismatchCount = 0;

        var tasks = Enumerable.Range(0, 100).Select(_ => Task.Run(async () =>
        {
            try
            {
                await store.TransitionAsync(new TransitionRequest
                {
                    ExecutionId = executionId,
                    FromStatus = WorkflowExecutionStateStatus.Running,
                    ToStatus = WorkflowExecutionStateStatus.Sleeping,
                    CurrentBlockPath = "/blocks/1",
                    VariablesJson = "{}",
                    WaitUntilUtc = DateTimeOffset.UtcNow.AddSeconds(30),
                    OwnedByReplicaId = "replica-test"
                });
                Interlocked.Increment(ref successCount);
            }
            catch (StateMismatchException)
            {
                Interlocked.Increment(ref mismatchCount);
            }
        })).ToList();

        await Task.WhenAll(tasks);

        successCount.Should().Be(1, "exactly one CAS should win the UPDATE … WHERE status = @from race");
        mismatchCount.Should().Be(99, "all other 99 attempts observe affected-rows == 0 and lose");

        var row = await store.GetByIdAsync(executionId);
        row!.Status.Should().Be(WorkflowExecutionStateStatus.Sleeping);
        row.Version.Should().Be(2, "version incremented exactly once");
    }

    [Fact]
    public async Task TransitionAsync_ThrowsStateMismatch_WhenStatusDiffers()
    {
        var (scopeFactory, db) = WireScope(nameof(TransitionAsync_ThrowsStateMismatch_WhenStatusDiffers));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        var executionId = await store.BeginAsync(workflowId, 1, "{}", null, null);

        await store.TransitionAsync(new TransitionRequest
        {
            ExecutionId = executionId,
            FromStatus = WorkflowExecutionStateStatus.Running,
            ToStatus = WorkflowExecutionStateStatus.Sleeping,
            CurrentBlockPath = "/blocks/0",
            VariablesJson = "{}",
            WaitUntilUtc = DateTimeOffset.UtcNow.AddSeconds(60)
        });

        var act = async () => await store.TransitionAsync(new TransitionRequest
        {
            ExecutionId = executionId,
            FromStatus = WorkflowExecutionStateStatus.Running,
            ToStatus = WorkflowExecutionStateStatus.Completed,
            CurrentBlockPath = "/blocks/1",
            VariablesJson = "{}"
        });

        await act.Should().ThrowAsync<StateMismatchException>()
            .Where(ex => ex.ExecutionId == executionId && ex.ExpectedFrom == WorkflowExecutionStateStatus.Running);
    }

    [Fact]
    public async Task The_library_reads_back_why_a_row_ended()
    {
        var (scopeFactory, db) = WireScope(nameof(The_library_reads_back_why_a_row_ended));
        var workflowId = await SeedWorkflowAsync(db);
        IWorkflowRunStateStore store = NewStore(scopeFactory);
        var executionId = await ((WorkflowExecutionStateStore)store).BeginAsync(workflowId, 1, "{}", null, null);

        await ((WorkflowExecutionStateStore)store).CompleteAsync(
            executionId, WorkflowExecutionStateStatus.Completed, "replayed_by_recovery");

        var row = await store.GetAsync(executionId, CancellationToken.None);
        row!.FailureReason.Should().Be("replayed_by_recovery");
    }

    [Fact]
    public async Task A_swap_that_names_a_node_the_row_has_walked_past_is_refused()
    {
        var (scopeFactory, db) = WireScope(nameof(A_swap_that_names_a_node_the_row_has_walked_past_is_refused));
        var workflowId = await SeedWorkflowAsync(db);
        IWorkflowRunStateStore store = NewStore(scopeFactory);
        var executionId = await ((WorkflowExecutionStateStore)store).BeginAsync(workflowId, 1, "{}", null, "replica-1");
        await ((WorkflowExecutionStateStore)store).TransitionAsync(new TransitionRequest
        {
            ExecutionId = executionId,
            FromStatus = WorkflowExecutionStateStatus.Running,
            ToStatus = WorkflowExecutionStateStatus.Suspended,
            CurrentBlockPath = "/blocks/second-wait",
            VariablesJson = "{}",
            OwnedByReplicaId = "replica-1"
        });

        var lateResume = await store.TransitionAsync(new WorkflowRunStateTransition
        {
            ExecutionId = executionId,
            FromStatus = WorkflowRunStateStatus.Suspended,
            ToStatus = WorkflowRunStateStatus.Running,
            CurrentBlockPath = "/blocks/first-wait",
            VariablesJson = "{}",
            OwnedByReplicaId = "replica-2",
            ExpectedCurrentBlockPath = "/blocks/first-wait"
        }, CancellationToken.None);

        lateResume.Should().BeFalse("the run parked at the first wait has walked on to the second");
        var row = await store.GetAsync(executionId, CancellationToken.None);
        row!.Status.Should().Be(WorkflowRunStateStatus.Suspended);
        row.CurrentBlockPath.Should().Be("/blocks/second-wait");
    }

    [Fact]
    public async Task A_swap_naming_the_token_of_a_park_the_run_has_left_is_refused()
    {
        var (scopeFactory, db) = WireScope(nameof(A_swap_naming_the_token_of_a_park_the_run_has_left_is_refused));
        var workflowId = await SeedWorkflowAsync(db);
        IWorkflowRunStateStore store = NewStore(scopeFactory);
        var executionId = await ((WorkflowExecutionStateStore)store).BeginAsync(workflowId, 1, "{}", null, "replica-1");
        const string node = "/blocks/sleep";
        const string firstPark = "reeveworkflow:parked:first";
        const string secondPark = "reeveworkflow:parked:second";

        await Park(store, executionId, node, firstPark);
        var woken = await store.TransitionAsync(new WorkflowRunStateTransition
        {
            ExecutionId = executionId,
            FromStatus = WorkflowRunStateStatus.Suspended,
            ToStatus = WorkflowRunStateStatus.Running,
            CurrentBlockPath = node,
            VariablesJson = "{}",
            OwnedByReplicaId = "replica-1",
            WaitForEventKey = "reeveworkflow:resumed:first",
            ExpectedCurrentBlockPath = node,
            ExpectedWaitForEventKey = firstPark
        }, CancellationToken.None);
        woken.Should().BeTrue("the first park's own token is what that resume was fenced on");
        await Park(store, executionId, node, secondPark);

        var stale = await store.TransitionAsync(new WorkflowRunStateTransition
        {
            ExecutionId = executionId,
            FromStatus = WorkflowRunStateStatus.Suspended,
            ToStatus = WorkflowRunStateStatus.Running,
            CurrentBlockPath = node,
            VariablesJson = "{}",
            OwnedByReplicaId = "replica-2",
            ExpectedCurrentBlockPath = node,
            ExpectedWaitForEventKey = firstPark
        }, CancellationToken.None);

        stale.Should().BeFalse("the run is parked at a second sleep on the same node, not at the one this row woke");
        var row = await store.GetAsync(executionId, CancellationToken.None);
        row!.Status.Should().Be(WorkflowRunStateStatus.Suspended);
        row.WaitForEventKey.Should().Be(secondPark, "an unread token is a fence the library cannot apply");
    }

    [Fact]
    public async Task A_swap_decided_on_a_read_is_refused_once_the_row_has_moved()
    {
        var (scopeFactory, db) = WireScope(nameof(A_swap_decided_on_a_read_is_refused_once_the_row_has_moved));
        var workflowId = await SeedWorkflowAsync(db);
        IWorkflowRunStateStore store = NewStore(scopeFactory);
        var executionId = await ((WorkflowExecutionStateStore)store).BeginAsync(workflowId, 1, "{}", null, "replica-1");

        var read = await store.GetAsync(executionId, CancellationToken.None);
        await ((WorkflowExecutionStateStore)store).TransitionAsync(new TransitionRequest
        {
            ExecutionId = executionId,
            FromStatus = WorkflowExecutionStateStatus.Running,
            ToStatus = WorkflowExecutionStateStatus.Running,
            CurrentBlockPath = "/blocks/0",
            VariablesJson = "{}",
            OwnedByReplicaId = "replica-2"
        });

        var retry = await store.TransitionAsync(new WorkflowRunStateTransition
        {
            ExecutionId = executionId,
            FromStatus = WorkflowRunStateStatus.Running,
            ToStatus = WorkflowRunStateStatus.Suspended,
            CurrentBlockPath = "/blocks/sleep",
            VariablesJson = "{}",
            ExpectedVersion = read!.Version
        }, CancellationToken.None);

        retry.Should().BeFalse("the row this retry was decided on is not the row it would have landed on");
        var row = await store.GetAsync(executionId, CancellationToken.None);
        row!.Status.Should().Be(WorkflowRunStateStatus.Running);
        row.Version.Should().BeGreaterThan(read.Version, "an unread version is a fence the library cannot apply");
    }

    private static async Task Park(IWorkflowRunStateStore store, Guid executionId, string node, string token)
    {
        var parked = await store.TransitionAsync(new WorkflowRunStateTransition
        {
            ExecutionId = executionId,
            FromStatus = WorkflowRunStateStatus.Running,
            ToStatus = WorkflowRunStateStatus.Suspended,
            CurrentBlockPath = node,
            VariablesJson = "{}",
            WaitForEventKey = token
        }, CancellationToken.None);
        parked.Should().BeTrue();
    }

    [Fact]
    public async Task A_run_does_not_end_a_row_a_peer_has_taken()
    {
        var (scopeFactory, db) = WireScope(nameof(A_run_does_not_end_a_row_a_peer_has_taken));
        var workflowId = await SeedWorkflowAsync(db);
        IWorkflowRunStateStore store = NewStore(scopeFactory);
        var executionId = await ((WorkflowExecutionStateStore)store).BeginAsync(workflowId, 1, "{}", null, "replica-1");
        await ((WorkflowExecutionStateStore)store).TransitionAsync(new TransitionRequest
        {
            ExecutionId = executionId,
            FromStatus = WorkflowExecutionStateStatus.Running,
            ToStatus = WorkflowExecutionStateStatus.Running,
            CurrentBlockPath = "/blocks/0",
            VariablesJson = "{}",
            OwnedByReplicaId = "replica-2"
        });

        var ended = await store.CompleteIfOwnedAsync(
            executionId, "replica-1", WorkflowRunStateStatus.Failed, "a failure of its own", CancellationToken.None);

        ended.Should().BeFalse("the row is in replica-2's name, which runs the run now");
        var row = await store.GetAsync(executionId, CancellationToken.None);
        row!.Status.Should().Be(WorkflowRunStateStatus.Running);
    }

    [Fact]
    public async Task A_row_handed_over_on_stop_keeps_its_place_and_changes_hands()
    {
        var (scopeFactory, db) = WireScope(nameof(A_row_handed_over_on_stop_keeps_its_place_and_changes_hands));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        var executionId = await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-stopping");

        await store.TransitionAsync(new TransitionRequest
        {
            ExecutionId = executionId,
            FromStatus = WorkflowExecutionStateStatus.Running,
            ToStatus = WorkflowExecutionStateStatus.Running,
            CurrentBlockPath = "/blocks/3",
            VariablesJson = """{"seen":1}""",
            OwnedByReplicaId = null,
            ExpectedOwnedByReplicaId = "replica-stopping"
        });

        var handedOver = await store.GetByIdAsync(executionId);
        handedOver!.Status.Should().Be(WorkflowExecutionStateStatus.Running,
            "a handover is not an ending: the run is still to be replayed");
        handedOver.OwnedByReplicaId.Should().BeNull("the stopping replica gave the row up");
        handedOver.CurrentBlockPath.Should().Be("/blocks/3", "and a release must not rewind where the run got");

        var endedByOldOwner = await ((IWorkflowRunStateStore)store).CompleteIfOwnedAsync(
            executionId, "replica-stopping", WorkflowRunStateStatus.Cancelled, "stopped", CancellationToken.None);
        endedByOldOwner.Should().BeFalse("the row names nobody now, and a released row is nobody's to end");
    }

    [Fact]
    public async Task A_run_ends_the_row_it_still_holds()
    {
        var (scopeFactory, db) = WireScope(nameof(A_run_ends_the_row_it_still_holds));
        var workflowId = await SeedWorkflowAsync(db);
        IWorkflowRunStateStore store = NewStore(scopeFactory);
        var executionId = await ((WorkflowExecutionStateStore)store).BeginAsync(workflowId, 1, "{}", null, "replica-1");

        var ended = await store.CompleteIfOwnedAsync(
            executionId, "replica-1", WorkflowRunStateStatus.Completed, null, CancellationToken.None);

        ended.Should().BeTrue();
        (await store.GetAsync(executionId, CancellationToken.None))!.Status
            .Should().Be(WorkflowRunStateStatus.Completed);
    }

    [Fact]
    public async Task A_claim_is_renewable_only_by_the_replica_holding_it_and_only_while_it_runs()
    {
        var (scopeFactory, db) = WireScope(nameof(A_claim_is_renewable_only_by_the_replica_holding_it_and_only_while_it_runs));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        var executionId = await store.BeginAsync(workflowId, 1, "{}", null, "replica-1");

        (await store.RenewClaimAsync(executionId, "replica-2")).Should().BeFalse(
            "a replica that lost the row must not take it back from whoever holds it now");
        (await store.RenewClaimAsync(Guid.NewGuid(), "replica-1")).Should().BeFalse();
        (await store.RenewClaimAsync(executionId, "replica-1")).Should().BeTrue();

        await store.CompleteAsync(executionId, WorkflowExecutionStateStatus.Completed);

        (await store.RenewClaimAsync(executionId, "replica-1")).Should().BeFalse(
            "a finished row must not be pushed back to looking live");
    }

    [Fact]
    public async Task A_parked_row_is_not_renewed_even_by_the_replica_that_parked_it()
    {
        var (scopeFactory, db) = WireScope(nameof(A_parked_row_is_not_renewed_even_by_the_replica_that_parked_it));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        var executionId = await store.BeginAsync(workflowId, 1, "{}", null, "replica-1");
        await SetStatusKeepingOwnerAsync(db, executionId, WorkflowExecutionStateStatus.Suspended);

        (await store.RenewClaimAsync(executionId, "replica-1")).Should().BeFalse();
    }

    [Fact]
    public async Task A_renewal_moves_the_clock_and_leaves_the_version_alone()
    {
        var (scopeFactory, db) = WireScope(nameof(A_renewal_moves_the_clock_and_leaves_the_version_alone));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        var executionId = await store.BeginAsync(workflowId, 1, "{}", null, "replica-1");
        var before = (await store.GetByIdAsync(executionId))!;
        await BackdateAsync(db, executionId, TimeSpan.FromMinutes(10));

        (await store.RenewClaimAsync(executionId, "replica-1")).Should().BeTrue();

        var after = (await store.GetByIdAsync(executionId))!;
        after.Version.Should().Be(before.Version);
        after.LastTransitionUtc.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1),
            "the backdated clock was pushed to now, which is what takes the row back inside the cutoff");

        await store.Invoking(s => s.CompleteAsync(
                executionId, WorkflowExecutionStateStatus.Completed, null, before.Version))
            .Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_fenced_ending_writes_the_same_audit_row_an_unfenced_one_does()
    {
        var audit = Substitute.For<Reeve.Application.Auditing.IAuditWriter>();
        var (scopeFactory, db) = WireScope(
            nameof(A_fenced_ending_writes_the_same_audit_row_an_unfenced_one_does), audit);
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        var executionId = await store.BeginAsync(workflowId, 1, "{}", null, "replica-1");

        (await store.CompleteIfOwnedAsync(
            executionId, "replica-1", WorkflowExecutionStateStatus.Failed, "because")).Should().BeTrue();

        await audit.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e =>
                e.Action == "workflow.execution.failed" && e.EntityId == executionId),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(WorkflowExecutionStateStatus.Completed)]
    [InlineData(WorkflowExecutionStateStatus.Cancelled)]
    public async Task An_ending_that_is_not_a_failure_writes_no_audit_row(WorkflowExecutionStateStatus status)
    {
        var audit = Substitute.For<Reeve.Application.Auditing.IAuditWriter>();
        var (scopeFactory, db) = WireScope(
            nameof(An_ending_that_is_not_a_failure_writes_no_audit_row) + status, audit);
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        var executionId = await store.BeginAsync(workflowId, 1, "{}", null, "replica-1");

        (await store.CompleteIfOwnedAsync(executionId, "replica-1", status, null)).Should().BeTrue();

        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task A_fenced_ending_a_peer_refused_writes_no_audit_row()
    {
        var audit = Substitute.For<Reeve.Application.Auditing.IAuditWriter>();
        var (scopeFactory, db) = WireScope(
            nameof(A_fenced_ending_a_peer_refused_writes_no_audit_row), audit);
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        var executionId = await store.BeginAsync(workflowId, 1, "{}", null, "replica-1");

        (await store.CompleteIfOwnedAsync(
            executionId, "replica-2", WorkflowExecutionStateStatus.Failed, "because")).Should().BeFalse();

        await audit.DidNotReceive().WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e => e.Action.StartsWith("workflow.execution.f")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_ended_run_still_names_the_replica_that_ended_it()
    {
        var (scopeFactory, db) = WireScope(nameof(An_ended_run_still_names_the_replica_that_ended_it));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);

        var fenced = await store.BeginAsync(workflowId, 1, "{}", null, "replica-a");
        (await ((IWorkflowRunStateStore)store).CompleteIfOwnedAsync(
            fenced, "replica-a", WorkflowRunStateStatus.Completed, null, CancellationToken.None))
            .Should().BeTrue();

        var unfenced = await store.BeginAsync(workflowId, 1, "{}", null, "replica-b");
        await store.CompleteAsync(unfenced, WorkflowExecutionStateStatus.Failed, "fell over");

        var hostFenced = await store.BeginAsync(workflowId, 1, "{}", null, "replica-c");
        (await store.CompleteIfOwnedAsync(
            hostFenced, "replica-c", WorkflowExecutionStateStatus.Cancelled, "asked to stop"))
            .Should().BeTrue();

        (await store.GetByIdAsync(fenced))!.OwnedByReplicaId.Should().Be("replica-a",
            "the library-facing owner-fenced ending must leave the name of whoever ended the run");
        (await store.GetByIdAsync(unfenced))!.OwnedByReplicaId.Should().Be("replica-b",
            "and so must the unfenced one, which is the path a run that threw takes");
        (await store.GetByIdAsync(hostFenced))!.OwnedByReplicaId.Should().Be("replica-c",
            "and so must Reeve's own, which is a separate write of the same intent");
    }

    [Fact]
    public async Task A_second_ending_in_the_same_replicas_name_is_refused()
    {
        var (scopeFactory, db) = WireScope(nameof(A_second_ending_in_the_same_replicas_name_is_refused));
        var workflowId = await SeedWorkflowAsync(db);
        IWorkflowRunStateStore store = NewStore(scopeFactory);
        var executionId = await ((WorkflowExecutionStateStore)store).BeginAsync(workflowId, 1, "{}", null, "replica-a");

        (await store.CompleteIfOwnedAsync(
            executionId, "replica-a", WorkflowRunStateStatus.Completed, null, CancellationToken.None))
            .Should().BeTrue();

        (await store.CompleteIfOwnedAsync(
            executionId, "replica-a", WorkflowRunStateStatus.Failed, "a second ending", CancellationToken.None))
            .Should().BeFalse("the owner matches now, so the status is the whole fence");

        var row = await ((WorkflowExecutionStateStore)store).GetByIdAsync(executionId);
        row!.Status.Should().Be(WorkflowExecutionStateStatus.Completed,
            "a run that completed must not be rewritten as failed by a straggler");
        row.FailureReason.Should().BeNull("and must not acquire a reason it never had");
    }

    [Fact]
    public async Task A_straggler_heartbeat_does_not_touch_a_run_that_has_ended()
    {
        var (scopeFactory, db) = WireScope(nameof(A_straggler_heartbeat_does_not_touch_a_run_that_has_ended));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        var executionId = await store.BeginAsync(workflowId, 1, "{}", null, "replica-a");

        (await ((IWorkflowRunStateStore)store).CompleteIfOwnedAsync(
            executionId, "replica-a", WorkflowRunStateStatus.Completed, null, CancellationToken.None))
            .Should().BeTrue();
        var ended = await store.GetByIdAsync(executionId);

        (await store.RenewClaimAsync(executionId, "replica-a")).Should().BeFalse(
            "a finished row must not be pushed back to looking live");

        var after = await store.GetByIdAsync(executionId);
        after!.LastTransitionUtc.Should().Be(ended!.LastTransitionUtc,
            "a refused beat that still wrote the clock restates how long ago this run ended");
        after.Version.Should().Be(ended.Version);
    }

    [Fact]
    public async Task The_librarys_paged_read_answers_this_hosts_runs()
    {
        var (scopeFactory, db) = WireScope(nameof(The_librarys_paged_read_answers_this_hosts_runs));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        IWorkflowRunStateStore paged = store;

        var started = new List<Guid>();
        for (var i = 0; i < 5; i++)
            started.Add(await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-1"));

        var first = await paged.ListByWorkflowAsync(
            workflowId, new WorkflowRunStatePageRequest { Limit = 2 }, CancellationToken.None);

        first.Rows.Should().HaveCount(2, "a page holds exactly the limit it was asked for while rows remain");
        first.NextCursor.Should().NotBeNull();

        var second = await paged.ListByWorkflowAsync(
            workflowId, new WorkflowRunStatePageRequest { Limit = 2, After = first.NextCursor },
            CancellationToken.None);
        var third = await paged.ListByWorkflowAsync(
            workflowId, new WorkflowRunStatePageRequest { Limit = 2, After = second.NextCursor },
            CancellationToken.None);

        second.Rows.Should().HaveCount(2);
        third.Rows.Should().HaveCount(1, "five runs read two at a time are 2, 2 and 1");
        third.NextCursor.Should().BeNull("the last page issues no cursor");

        var walked = first.Rows.Concat(second.Rows).Concat(third.Rows).Select(r => r.ExecutionId).ToList();
        walked.Should().OnlyHaveUniqueItems("a run must not be on two pages");
        walked.Should().BeEquivalentTo(started, "and every run must be on one");
    }

    [Fact]
    public async Task A_page_does_not_carry_the_checkpoints_of_the_runs_it_lists()
    {
        var recorder = new RecordedSelects();
        var (scopeFactory, db) = WireScope(
            nameof(A_page_does_not_carry_the_checkpoints_of_the_runs_it_lists), interceptors: [recorder]);
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        IWorkflowRunStateStore paged = store;

        var executionId = await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-1");
        var fat = "{\"blob\":\"" + new string('x', 64 * 1024) + "\"}";
        await store.TransitionAsync(new TransitionRequest
        {
            ExecutionId = executionId,
            FromStatus = WorkflowExecutionStateStatus.Running,
            ToStatus = WorkflowExecutionStateStatus.Running,
            CurrentBlockPath = "/blocks/1",
            VariablesJson = fat,
            OwnedByReplicaId = "replica-1"
        });

        recorder.Selects.Clear();
        var page = await paged.ListByWorkflowAsync(
            workflowId, new WorkflowRunStatePageRequest { Limit = 10 }, CancellationToken.None);

        page.Rows.Should().ContainSingle();
        var row = page.Rows[0];
        row.ExecutionId.Should().Be(executionId);
        row.CurrentBlockPath.Should().Be("/blocks/1", "the summary still says where the run got to");
        row.OwnedByReplicaId.Should().Be("replica-1");

        var select = recorder.Selects.Should().ContainSingle(
            s => s.Contains("workflow_executions_state", StringComparison.Ordinal)).Which;
        select.Should().NotContain("variables_json", "the checkpoint stays in the database");
        select.Should().NotContain("pinned_versions_json", "and so does everything else a list does not render");
        select.Should().Contain("started_at_utc", "while what a list does render is read");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(WorkflowRunStatePageRequest.MaxLimit + 1)]
    [InlineData(int.MaxValue)]
    public async Task A_page_refuses_a_limit_it_cannot_serve(int limit)
    {
        var (scopeFactory, db) = WireScope(nameof(A_page_refuses_a_limit_it_cannot_serve) + limit);
        var workflowId = await SeedWorkflowAsync(db);
        IWorkflowRunStateStore paged = NewStore(scopeFactory);

        var refuse = async () => await paged.ListByWorkflowAsync(
            workflowId, new WorkflowRunStatePageRequest { Limit = limit }, CancellationToken.None);

        await refuse.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task A_cursor_this_store_never_issued_is_refused()
    {
        var (scopeFactory, db) = WireScope(nameof(A_cursor_this_store_never_issued_is_refused));
        var workflowId = await SeedWorkflowAsync(db);
        IWorkflowRunStateStore paged = NewStore(scopeFactory);

        var bads = new[]
        {
            "not-a-cursor",
            "!!!!",
            new string('A', 4096),
            Convert.ToBase64String(new byte[8]),
            Convert.ToBase64String(new byte[16])
        };

        foreach (var bad in bads)
        {
            var refuse = async () => await paged.ListByWorkflowAsync(
                workflowId, new WorkflowRunStatePageRequest { Limit = 10, After = bad }, CancellationToken.None);

            (await refuse.Should().ThrowAsync<ArgumentException>())
                .And.Message.Should().NotContain(bad, "a refusal must not hand the caller's string back");
        }
    }

    [Fact]
    public async Task A_page_can_be_asked_for_one_status()
    {
        var (scopeFactory, db) = WireScope(nameof(A_page_can_be_asked_for_one_status));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        IWorkflowRunStateStore paged = store;

        var failed = await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-1");
        await store.CompleteAsync(failed, WorkflowExecutionStateStatus.Failed, "fell over");
        var running = await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-1");

        var page = await paged.ListByWorkflowAsync(
            workflowId,
            new WorkflowRunStatePageRequest { Limit = 10, Statuses = [WorkflowRunStateStatus.Failed] },
            CancellationToken.None);

        page.Rows.Select(r => r.ExecutionId).Should().Equal(failed);
        page.Rows[0].FailureReason.Should().Be("fell over");
        page.Rows[0].CompletedAtUtc.Should().NotBeNull();
        page.Rows.Should().NotContain(r => r.ExecutionId == running);
    }

    [Fact]
    public async Task The_librarys_paged_read_and_the_read_the_run_list_keeps_agree_on_one_workflows_runs()
    {
        var (scopeFactory, db) = WireScope(
            nameof(The_librarys_paged_read_and_the_read_the_run_list_keeps_agree_on_one_workflows_runs));
        var workflowId = await SeedWorkflowAsync(db);
        var otherWorkflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        IWorkflowRunStateStore paged = store;

        for (var i = 0; i < 5; i++)
            await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-1");
        await store.BeginAsync(otherWorkflowId, 1, "{}", "manual", "replica-1");

        var ownList = await store.ListAsync(workflowId, pageSize: 50);
        var libraryPage = await paged.ListByWorkflowAsync(
            workflowId, new WorkflowRunStatePageRequest { Limit = 50 }, CancellationToken.None);

        libraryPage.Rows.Select(row => row.ExecutionId).Should().Equal(
            ownList.Select(row => row.ExecutionId),
            "the same runs in the same order, or a repoint reorders the screen without saying so");
        libraryPage.Rows.Should().HaveCount(5, "and neither read may reach into another workflow's runs");
    }

    [Fact]
    public async Task The_run_lists_read_orders_by_more_than_the_instant_two_runs_can_share()
    {
        var recorder = new RecordedSelects();
        var (scopeFactory, db) = WireScope(
            nameof(The_run_lists_read_orders_by_more_than_the_instant_two_runs_can_share), interceptors: [recorder]);
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-1");
        await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-1");

        recorder.Selects.Clear();
        await store.ListAsync(workflowId, pageSize: 1);

        var select = recorder.Selects.Should().ContainSingle(
            s => s.Contains("workflow_executions_state", StringComparison.Ordinal)).Which;
        var ordering = select[select.IndexOf("ORDER BY", StringComparison.Ordinal)..];
        ordering.Should().Contain("started_at_utc", "newest first is what the screen shows");
        ordering.Should().Contain("execution_id", "and the tie is broken, or page two is not the page after page one");
    }

    [Fact]
    public async Task The_two_reads_agree_on_a_status_the_screen_can_ask_for()
    {
        var (scopeFactory, db) = WireScope(nameof(The_two_reads_agree_on_a_status_the_screen_can_ask_for));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        IWorkflowRunStateStore paged = store;

        var failed = await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-1");
        await store.CompleteAsync(failed, WorkflowExecutionStateStatus.Failed, "fell over");
        await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-1");

        var ownList = await store.ListAsync(
            workflowId, [WorkflowExecutionStateStatus.Failed], pageSize: 50);
        var libraryPage = await paged.ListByWorkflowAsync(
            workflowId,
            new WorkflowRunStatePageRequest { Limit = 50, Statuses = [WorkflowRunStateStatus.Failed] },
            CancellationToken.None);

        libraryPage.Rows.Select(row => row.ExecutionId).Should().Equal(ownList.Select(row => row.ExecutionId));
        libraryPage.Rows.Select(row => row.ExecutionId).Should().Equal(failed);
    }

    [Fact]
    public async Task The_admin_list_narrowed_to_runs_by_id_keeps_its_status_filter_and_an_empty_set_matches_nothing()
    {
        var (scopeFactory, db) = WireScope(
            nameof(The_admin_list_narrowed_to_runs_by_id_keeps_its_status_filter_and_an_empty_set_matches_nothing));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        var running = await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-1");
        var ended = await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-1");
        await store.CompleteAsync(ended, WorkflowExecutionStateStatus.Completed);
        await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-1");

        var named = await store.ListAsync(executionIds: [running, ended]);
        var namedLive = await store.ListAsync(
            statusFilter: [WorkflowExecutionStateStatus.Running, WorkflowExecutionStateStatus.Suspended], executionIds: [running, ended]);
        var none = await store.ListAsync(executionIds: []);

        named.Select(row => row.ExecutionId).Should().BeEquivalentTo([running, ended]);
        namedLive.Select(row => row.ExecutionId).Should().Equal(running);
        none.Should().BeEmpty("a plugin no live run uses lists no run, not every run");
    }

    private sealed class RecordedSelects : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public List<string> Selects { get; } = [];

        private void Note(System.Data.Common.DbCommand command)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                lock (Selects) Selects.Add(command.CommandText);
        }

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result)
        {
            Note(command);
            return result;
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Note(command);
            return ValueTask.FromResult(result);
        }
    }

    private static async Task SetStatusKeepingOwnerAsync(
        ReeveDbContext db, Guid executionId, WorkflowExecutionStateStatus status) =>
        await db.Database.ExecuteSqlAsync($"""
            UPDATE automation.workflow_executions_state
            SET    status = {status.ToString()}
            WHERE  execution_id = {executionId}
            """);

    [Fact]
    public async Task A_run_this_host_wrote_is_claimed_by_the_recovery_store_the_seam_holds()
    {
        var (scopeFactory, db) = WireScope(
            nameof(A_run_this_host_wrote_is_claimed_by_the_recovery_store_the_seam_holds));
        var workflowId = await SeedWorkflowAsync(db);
        var store = NewStore(scopeFactory);
        var executionId = await store.BeginAsync(workflowId, 1, "{}", "manual", "replica-dead");
        await BackdateAsync(db, executionId, TimeSpan.FromMinutes(10));

        IWorkflowRunRecoveryStore recovery = new ReeveWorkflowRunRecoveryStore(scopeFactory);
        var claimed = await recovery.ClaimAbandonedRunsAsync(
            new WorkflowRunRecoveryClaim
            {
                AbandonedAfter = TimeSpan.FromMinutes(5), BatchSize = 10, ClaimedByReplicaId = "replica-live"
            },
            CancellationToken.None);

        claimed.Select(row => row.ExecutionId).Should().Contain(executionId,
            "the sweep reads the table this host's run-state store writes, or it finds nothing for ever");
        (await store.GetByIdAsync(executionId))!.OwnedByReplicaId.Should().Be("replica-live",
            "and the claim it makes lands on this host's own row");

        (await recovery.RenewClaimAsync(executionId, "replica-live", CancellationToken.None))
            .Should().BeTrue();
        (await recovery.RenewClaimAsync(executionId, "replica-other", CancellationToken.None))
            .Should().BeFalse("a renewal fences on the name the claim wrote");
    }

    private static async Task BackdateAsync(ReeveDbContext db, Guid executionId, TimeSpan by) =>
        await db.Database.ExecuteSqlAsync($"""
            UPDATE automation.workflow_executions_state
            SET    last_transition_utc = last_transition_utc - {by}
            WHERE  execution_id = {executionId}
            """);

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
