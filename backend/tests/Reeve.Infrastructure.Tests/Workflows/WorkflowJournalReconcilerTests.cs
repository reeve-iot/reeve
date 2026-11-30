using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workflows;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows;

public sealed class WorkflowJournalReconcilerTests
{
    private sealed class FoundStore(params StrandedJournalEntry[] stranded) : IStrandedJournalEntryStore
    {
        public DateTimeOffset? AskedFor { get; private set; }
        public int? AskedForBatch { get; private set; }
        public Exception? Throws { get; set; }

        public Task<IReadOnlyList<StrandedJournalEntry>> FindStrandedAsync(
            DateTimeOffset openedBefore, int maxBatch, CancellationToken cancellationToken = default)
        {
            AskedFor = openedBefore;
            AskedForBatch = maxBatch;
            if (Throws is not null) throw Throws;
            return Task.FromResult<IReadOnlyList<StrandedJournalEntry>>(stranded);
        }
    }

    private static StrandedJournalEntry Stranded(
        WorkflowExecutionStateStatus status, string? reason = null, Guid? entryId = null) => new()
    {
        EntryId = entryId ?? Guid.NewGuid(),
        ExecutionId = Guid.NewGuid(),
        StateStatus = status,
        FailureReason = reason,
        OpenedAtUtc = DateTimeOffset.UtcNow.AddHours(-3),
    };

    private static WorkflowExecutionLog OpenEntry(Guid id) => new(
        id, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null,
        WorkflowExecutionStatus.Running, DateTimeOffset.UtcNow.AddHours(-3));

    private static (WorkflowJournalReconciler Reconciler, IWorkflowRunJournal Journal) Build(
        IStrandedJournalEntryStore store, WorkflowOptions? options = null)
    {
        var journal = Substitute.For<IWorkflowRunJournal>();
        var scope = Substitute.For<IWorkflowRunScope>();
        scope.Journal.Returns(journal);
        var scopes = Substitute.For<IWorkflowRunScopeFactory>();
        scopes.CreateScope().Returns(scope);

        return (new WorkflowJournalReconciler(
            store,
            Reeve.Tests.Shared.TestWorkflowEngine.InertResumer(scopes),
            scopes,
            Options.Create(options ?? new WorkflowOptions()),
            NullLogger<WorkflowJournalReconciler>.Instance), journal);
    }

    [Theory]
    [InlineData(WorkflowExecutionStateStatus.Completed, null, WorkflowExecutionStatus.Succeeded)]
    [InlineData(WorkflowExecutionStateStatus.Completed, "", WorkflowExecutionStatus.Cancelled)]
    [InlineData(WorkflowExecutionStateStatus.Completed, "ended by a sweep", WorkflowExecutionStatus.Cancelled)]
    [InlineData(WorkflowExecutionStateStatus.Failed, null, WorkflowExecutionStatus.Failed)]
    [InlineData(WorkflowExecutionStateStatus.Failed, "boom", WorkflowExecutionStatus.Failed)]
    [InlineData(WorkflowExecutionStateStatus.Cancelled, null, WorkflowExecutionStatus.Cancelled)]
    public void The_ending_is_spelled_from_the_row_the_way_the_package_spells_it(
        WorkflowExecutionStateStatus rowEnded, string? reason, WorkflowExecutionStatus expected)
    {
        WorkflowJournalReconciler.EndingFor(Stranded(rowEnded, reason)).Status.Should().Be(expected);
    }

    [Theory]
    [InlineData(WorkflowExecutionStateStatus.Failed)]
    [InlineData(WorkflowExecutionStateStatus.Cancelled)]
    [InlineData(WorkflowExecutionStateStatus.Completed)]
    public void A_run_another_run_took_over_cancels_the_entry_whatever_the_row_says(
        WorkflowExecutionStateStatus rowEnded)
    {
        WorkflowJournalReconciler.EndingFor(
                Stranded(rowEnded, ReeveWorkflow.Core.Execution.WorkflowRunRecoverySweep.DispatchedByAnotherRunReason))
            .Status.Should().Be(WorkflowExecutionStatus.Cancelled);
    }

    [Fact]
    public void The_row_s_reason_is_carried_into_the_entry()
    {
        var (_, reason) = WorkflowJournalReconciler.EndingFor(
            Stranded(WorkflowExecutionStateStatus.Failed, "resume_failed: boom"));

        reason.Should().Contain("resume_failed: boom")
            .And.Contain(WorkflowJournalReconciler.StrandedReason);

        WorkflowJournalReconciler.EndingFor(
                Stranded(WorkflowExecutionStateStatus.Failed, "resume_dispatch_failed: boom"))
            .Reason.Should().Contain("resume_dispatch_failed: boom");
    }

    [Fact]
    public void A_row_that_named_no_reason_still_reads()
    {
        var (_, reason) = WorkflowJournalReconciler.EndingFor(Stranded(WorkflowExecutionStateStatus.Cancelled));

        reason.Should().Contain("Cancelled").And.Contain("no reason").And.NotContain("()");
    }

    [Fact]
    public void A_finished_run_s_entry_is_closed_without_a_reason()
    {
        WorkflowJournalReconciler.EndingFor(Stranded(WorkflowExecutionStateStatus.Completed))
            .Should().Be((WorkflowExecutionStatus.Succeeded, (string?)null));
    }

    [Fact]
    public async Task A_finished_run_s_entry_is_written_with_no_error_message()
    {
        var stranded = Stranded(WorkflowExecutionStateStatus.Completed);
        var (reconciler, journal) = Build(new FoundStore(stranded));
        var entry = OpenEntry(stranded.EntryId);
        journal.LoadRunAsync(stranded.EntryId, Arg.Any<CancellationToken>()).Returns(entry);

        await reconciler.RunCycleAsync(CancellationToken.None);

        entry.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        entry.ErrorMessage.Should().BeNull();
        entry.CompletedAtUtc.Should().NotBeNull();
        await journal.Received(1).SaveRunAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_finished_run_s_entry_a_peer_already_ended_is_left_as_it_is(bool gone)
    {
        var stranded = Stranded(WorkflowExecutionStateStatus.Completed);
        var (reconciler, journal) = Build(new FoundStore(stranded));
        var entry = OpenEntry(stranded.EntryId);
        entry.Complete(WorkflowExecutionStatus.Cancelled, DateTimeOffset.UtcNow, "a peer got here first");
        journal.LoadRunAsync(stranded.EntryId, Arg.Any<CancellationToken>()).Returns(gone ? null : entry);

        await reconciler.RunCycleAsync(CancellationToken.None);

        entry.Status.Should().Be(WorkflowExecutionStatus.Cancelled);
        entry.ErrorMessage.Should().Be("a peer got here first");
        await journal.DidNotReceiveWithAnyArgs().SaveRunAsync(default);
    }

    [Fact]
    public async Task Every_entry_found_is_closed()
    {
        var first = Stranded(WorkflowExecutionStateStatus.Failed, "a");
        var second = Stranded(WorkflowExecutionStateStatus.Cancelled, "b");
        var (reconciler, journal) = Build(new FoundStore(first, second));

        await reconciler.RunCycleAsync(CancellationToken.None);

        await journal.Received(1).LoadRunAsync(first.EntryId, Arg.Any<CancellationToken>());
        await journal.Received(1).LoadRunAsync(second.EntryId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_ending_the_pass_worked_out_is_the_one_written_onto_the_entry()
    {
        var stranded = Stranded(WorkflowExecutionStateStatus.Failed, "resume_dispatch_failed: boom");
        var (reconciler, journal) = Build(new FoundStore(stranded));
        var entry = OpenEntry(stranded.EntryId);
        journal.LoadRunAsync(stranded.EntryId, Arg.Any<CancellationToken>()).Returns(entry);

        await reconciler.RunCycleAsync(CancellationToken.None);

        entry.Status.Should().Be(WorkflowExecutionStatus.Failed);
        entry.ErrorMessage.Should().Contain("resume_dispatch_failed: boom");
        entry.CompletedAtUtc.Should().NotBeNull();
        await journal.Received(1).SaveRunAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_close_that_fails_does_not_stop_the_rest_of_the_batch()
    {
        var refused = Stranded(WorkflowExecutionStateStatus.Failed, "a");
        var next = Stranded(WorkflowExecutionStateStatus.Cancelled, "b");
        var (reconciler, journal) = Build(new FoundStore(refused, next));
        journal.LoadRunAsync(refused.EntryId, Arg.Any<CancellationToken>()).Returns(OpenEntry(refused.EntryId));
        journal.SaveRunAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("the database said no")));

        await reconciler.Invoking(r => r.RunCycleAsync(CancellationToken.None)).Should().NotThrowAsync();

        await journal.Received(1).LoadRunAsync(next.EntryId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_finished_run_s_entry_whose_write_fails_does_not_stop_the_rest_of_the_batch()
    {
        var refused = Stranded(WorkflowExecutionStateStatus.Completed);
        var next = Stranded(WorkflowExecutionStateStatus.Cancelled, "b");
        var (reconciler, journal) = Build(new FoundStore(refused, next));
        journal.LoadRunAsync(refused.EntryId, Arg.Any<CancellationToken>()).Returns(OpenEntry(refused.EntryId));
        journal.SaveRunAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("the database said no")));

        await reconciler.Invoking(r => r.RunCycleAsync(CancellationToken.None)).Should().NotThrowAsync();

        await journal.Received(1).LoadRunAsync(next.EntryId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_empty_pass_touches_nothing()
    {
        var (reconciler, journal) = Build(new FoundStore());

        await reconciler.RunCycleAsync(CancellationToken.None);

        await journal.DidNotReceiveWithAnyArgs().LoadRunAsync(default, default);
    }

    [Fact]
    public async Task A_read_that_fails_ends_the_pass_without_throwing()
    {
        var store = new FoundStore { Throws = new InvalidOperationException("the database said no") };
        var (reconciler, _) = Build(store);

        await reconciler.Invoking(r => r.RunCycleAsync(CancellationToken.None)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_shutdown_during_the_read_is_not_swallowed()
    {
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        var store = new FoundStore { Throws = new OperationCanceledException(stopping.Token) };
        var (reconciler, _) = Build(store);

        await reconciler.Invoking(r => r.RunCycleAsync(stopping.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_shutdown_between_two_closes_stops_the_pass()
    {
        using var stopping = new CancellationTokenSource();
        var first = Stranded(WorkflowExecutionStateStatus.Failed, "a");
        var second = Stranded(WorkflowExecutionStateStatus.Cancelled, "b");
        var (reconciler, journal) = Build(new FoundStore(first, second));
        journal.LoadRunAsync(first.EntryId, Arg.Any<CancellationToken>())
            .Returns(_ => { stopping.Cancel(); return Task.FromResult<WorkflowExecutionLog?>(null); });

        await reconciler.Invoking(r => r.RunCycleAsync(stopping.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        await journal.DidNotReceive().LoadRunAsync(second.EntryId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_grace_period_and_the_batch_are_the_configured_ones()
    {
        var store = new FoundStore();
        var (reconciler, _) = Build(store, new WorkflowOptions
        {
            JournalReconcileGraceMinutes = 45,
            JournalReconcileMaxBatch = 7,
        });

        await reconciler.RunCycleAsync(CancellationToken.None);

        store.AskedForBatch.Should().Be(7);
        store.AskedFor.Should().BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(-45), TimeSpan.FromMinutes(1));
    }
}
