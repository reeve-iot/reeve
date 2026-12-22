#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Automations;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Workflows;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows;

public sealed class WorkflowRunCancellerTests
{
    private readonly IWorkflowExecutionStateStore _store = Substitute.For<IWorkflowExecutionStateStore>();
    private readonly IWorkflowSuspensionService _suspensions = Substitute.For<IWorkflowSuspensionService>();
    private readonly IWorkflowExecutionNotifier _notifier = Substitute.For<IWorkflowExecutionNotifier>();
    private readonly IMachineRunStore _machineRuns = Substitute.For<IMachineRunStore>();
    private readonly IBackendCluster _cluster = Substitute.For<IBackendCluster>();
    private readonly IWorkflowGrain _grain = Substitute.For<IWorkflowGrain>();
    private readonly Guid _workflowId = Guid.NewGuid();

    public WorkflowRunCancellerTests() =>
        _store.ListChildrenAsync(default!, default!, default).ReturnsForAnyArgs(Array.Empty<Guid>());

    private WorkflowRunCanceller Canceller() =>
        new(_store, _suspensions, runResumer: null!, _notifier, _machineRuns, _cluster, NullLogger<WorkflowRunCanceller>.Instance);

    private WorkflowExecutionStateRow Seed(WorkflowExecutionStateStatus status)
    {
        var row = new WorkflowExecutionStateRow
        {
            ExecutionId = Guid.NewGuid(),
            WorkflowId = _workflowId,
            WorkflowVersion = 1,
            Status = status,
            VariablesJson = "{}",
        };
        _store.GetByIdAsync(row.ExecutionId, Arg.Any<CancellationToken>()).Returns(row);
        return row;
    }

    [Theory]
    [InlineData(WorkflowExecutionStateStatus.Pending)]
    [InlineData(WorkflowExecutionStateStatus.Running)]
    [InlineData(WorkflowExecutionStateStatus.Sleeping)]
    [InlineData(WorkflowExecutionStateStatus.Waiting)]
    [InlineData(WorkflowExecutionStateStatus.Suspended)]
    public async Task A_live_run_of_the_named_workflow_is_moved_to_cancelled_from_the_status_it_was_read_in(WorkflowExecutionStateStatus status)
    {
        var row = Seed(status);

        var result = await Canceller().CancelAsync(row.ExecutionId, _workflowId, CancellationToken.None);

        result.Outcome.Should().Be(WorkflowRunCancelOutcome.Cancelled);
        await _store.Received(1).TransitionAsync(
            Arg.Is<TransitionRequest>(request => request.ExecutionId == row.ExecutionId && request.FromStatus == status
                                                 && request.ToStatus == WorkflowExecutionStateStatus.Cancelled),
            Arg.Any<CancellationToken>());
        await _suspensions.Received(1).CancelParksOfStateRowAsync(
            _workflowId, row.ExecutionId, status == WorkflowExecutionStateStatus.Suspended,
            ParkedRunJournalEnding.CancelledByUser, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_run_of_another_workflow_is_not_found_through_this_one_and_is_left_alone()
    {
        var row = Seed(WorkflowExecutionStateStatus.Waiting);

        var throughOther = await Canceller().CancelAsync(row.ExecutionId, Guid.NewGuid(), CancellationToken.None);
        var unknown = await Canceller().CancelAsync(Guid.NewGuid(), null, CancellationToken.None);

        throughOther.Outcome.Should().Be(WorkflowRunCancelOutcome.NotFound);
        unknown.Outcome.Should().Be(WorkflowRunCancelOutcome.NotFound);
        await _store.DidNotReceiveWithAnyArgs().TransitionAsync(default!, default);
    }

    [Theory]
    [InlineData(WorkflowExecutionStateStatus.Completed)]
    [InlineData(WorkflowExecutionStateStatus.Failed)]
    [InlineData(WorkflowExecutionStateStatus.Cancelled)]
    public async Task An_ended_run_is_reported_with_its_ending_and_not_written(WorkflowExecutionStateStatus status)
    {
        var row = Seed(status);

        var result = await Canceller().CancelAsync(row.ExecutionId, null, CancellationToken.None);

        result.Should().Be(new WorkflowRunCancelResult(WorkflowRunCancelOutcome.AlreadyEnded, status));
        await _store.DidNotReceiveWithAnyArgs().TransitionAsync(default!, default);
    }

    [Fact]
    public async Task A_run_that_moved_between_the_read_and_the_write_is_reported_and_its_sleeps_are_kept()
    {
        var row = Seed(WorkflowExecutionStateStatus.Running);
        _store.TransitionAsync(Arg.Any<TransitionRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new StateMismatchException(row.ExecutionId, WorkflowExecutionStateStatus.Running, "Completed"));

        var result = await Canceller().CancelAsync(row.ExecutionId, _workflowId, CancellationToken.None);

        result.Outcome.Should().Be(WorkflowRunCancelOutcome.ChangedConcurrently);
        await _suspensions.DidNotReceiveWithAnyArgs().CancelParksOfStateRowAsync(default, default, default, default!, default);
    }

    [Fact]
    public async Task A_wait_the_cancel_ends_is_reported_to_the_run_view_as_ended_by_the_cancel()
    {
        var row = Seed(WorkflowExecutionStateStatus.Suspended);
        var park = Park(WorkflowSuspensionKind.Predicate);
        _suspensions.CancelParksOfStateRowAsync(_workflowId, row.ExecutionId, true,
                ParkedRunJournalEnding.CancelledByUser, Arg.Any<CancellationToken>())
            .Returns([park]);

        var result = await Canceller().CancelAsync(row.ExecutionId, _workflowId, CancellationToken.None);

        result.Outcome.Should().Be(WorkflowRunCancelOutcome.Cancelled);
        await _notifier.Received(1).NotifyNodeFailedAsync(
            _workflowId, park.ExecutionLogId, "waiting-node", Arg.Any<IReadOnlyDictionary<string, object?>>(),
            Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cancelling_a_run_parked_on_a_sub_workflow_cancels_the_child_run_it_waits_for()
    {
        var parent = Seed(WorkflowExecutionStateStatus.Suspended);
        var park = Park(WorkflowSuspensionKind.SubWorkflow);
        _suspensions.CancelParksOfStateRowAsync(_workflowId, parent.ExecutionId, true,
                ParkedRunJournalEnding.CancelledByUser, Arg.Any<CancellationToken>())
            .Returns([park]);
        var child = Seed(WorkflowExecutionStateStatus.Suspended);
        _store.ListChildrenAsync(
                Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(park.ExecutionLogId)),
                Arg.Any<IReadOnlyCollection<WorkflowExecutionStateStatus>>(), Arg.Any<CancellationToken>())
            .Returns([child.ExecutionId]);

        var result = await Canceller().CancelAsync(parent.ExecutionId, _workflowId, CancellationToken.None);

        result.Outcome.Should().Be(WorkflowRunCancelOutcome.Cancelled);
        await _store.Received(1).TransitionAsync(
            Arg.Is<TransitionRequest>(request => request.ExecutionId == child.ExecutionId
                                                 && request.ToStatus == WorkflowExecutionStateStatus.Cancelled),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_run_listed_among_its_own_descendants_is_cancelled_once()
    {
        var parent = Seed(WorkflowExecutionStateStatus.Running);
        var child = Seed(WorkflowExecutionStateStatus.Running);
        _store.ListChildrenAsync(
                Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(parent.ExecutionId)),
                Arg.Any<IReadOnlyCollection<WorkflowExecutionStateStatus>>(), Arg.Any<CancellationToken>())
            .Returns([child.ExecutionId]);
        _store.ListChildrenAsync(
                Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(child.ExecutionId)),
                Arg.Any<IReadOnlyCollection<WorkflowExecutionStateStatus>>(), Arg.Any<CancellationToken>())
            .Returns([parent.ExecutionId]);

        await Canceller().CancelAsync(parent.ExecutionId, _workflowId, CancellationToken.None);

        await _store.Received(1).TransitionAsync(
            Arg.Is<TransitionRequest>(request => request.ExecutionId == parent.ExecutionId), Arg.Any<CancellationToken>());
        await _store.Received(1).TransitionAsync(
            Arg.Is<TransitionRequest>(request => request.ExecutionId == child.ExecutionId), Arg.Any<CancellationToken>());
    }

    private WorkflowSuspension Park(WorkflowSuspensionKind kind) =>
        new(Guid.NewGuid(), Guid.NewGuid(), _workflowId, "waiting-node", kind, "{}", "{}",
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(9));

    [Theory]
    [InlineData(MachineRunState.Parked, WorkflowCancelAnswer.Cancelled)]
    [InlineData(MachineRunState.Queued, WorkflowCancelAnswer.Cancelled)]
    [InlineData(MachineRunState.Running, WorkflowCancelAnswer.ForwardedToRun)]
    public async Task A_machine_run_is_cancelled_through_the_grain_of_its_workflow(MachineRunState state, WorkflowCancelAnswer answer)
    {
        var id = SeedMachine(state, answer);

        var result = await Canceller().CancelAsync(id, _workflowId, CancellationToken.None);

        result.Should().Be(new WorkflowRunCancelResult(WorkflowRunCancelOutcome.Cancelled));
        await _grain.Received(1).Cancel(id);
        await _store.DidNotReceiveWithAnyArgs().GetByIdAsync(default, default);
    }

    [Theory]
    [InlineData(MachineRunState.Finished, MachineRunOutcome.TimedOut, WorkflowCancelAnswer.AlreadyFinished, WorkflowRunCancelOutcome.AlreadyEnded, WorkflowExecutionStateStatus.Failed)]
    [InlineData(MachineRunState.Finished, MachineRunOutcome.Completed, WorkflowCancelAnswer.AlreadyFinished, WorkflowRunCancelOutcome.AlreadyEnded, WorkflowExecutionStateStatus.Completed)]
    [InlineData(MachineRunState.Running, null, WorkflowCancelAnswer.AlreadyFinished, WorkflowRunCancelOutcome.ChangedConcurrently, null)]
    [InlineData(MachineRunState.Running, null, WorkflowCancelAnswer.Missing, WorkflowRunCancelOutcome.NotFound, null)]
    public async Task A_machine_run_the_grain_cannot_cancel_is_reported(
        MachineRunState state, MachineRunOutcome? outcome, WorkflowCancelAnswer answer,
        WorkflowRunCancelOutcome expected, WorkflowExecutionStateStatus? ended)
    {
        var id = SeedMachine(state, answer, outcome);

        var result = await Canceller().CancelAsync(id, null, CancellationToken.None);

        result.Should().Be(new WorkflowRunCancelResult(expected, ended));
    }

    [Fact]
    public async Task A_machine_run_of_another_workflow_is_not_found_and_no_grain_is_asked()
    {
        var id = SeedMachine(MachineRunState.Running, WorkflowCancelAnswer.Cancelled);

        var result = await Canceller().CancelAsync(id, Guid.NewGuid(), CancellationToken.None);

        result.Outcome.Should().Be(WorkflowRunCancelOutcome.NotFound);
        _ = _cluster.DidNotReceive().Grains;
    }

    [Fact]
    public async Task A_run_without_a_machine_row_is_cancelled_without_asking_the_silo()
    {
        var row = Seed(WorkflowExecutionStateStatus.Running);

        var result = await Canceller().CancelAsync(row.ExecutionId, null, CancellationToken.None);

        result.Outcome.Should().Be(WorkflowRunCancelOutcome.Cancelled);
        _ = _cluster.DidNotReceive().Grains;
    }

    private Guid SeedMachine(MachineRunState state, WorkflowCancelAnswer answer, MachineRunOutcome? outcome = null)
    {
        var id = Guid.NewGuid();
        var row = new MachineRunRow(
            id, _workflowId, state, state == MachineRunState.Parked ? MachineRunParkedKind.Trigger : null, outcome, 1, 0, 1,
            Guid.NewGuid(), null, WorkflowStartKind.Manual, WorkflowTraceMode.Full, true, DateTimeOffset.UnixEpoch, null, null);
        _machineRuns.FindAsync(id, Arg.Any<CancellationToken>()).Returns(new MachineRunSnapshot(row, [], "{}"));
        _cluster.Grains.GetGrain<IWorkflowGrain>(_workflowId).Returns(_grain);
        _grain.Cancel(id).Returns(answer);
        _cluster.ClearReceivedCalls();
        return id;
    }
}
