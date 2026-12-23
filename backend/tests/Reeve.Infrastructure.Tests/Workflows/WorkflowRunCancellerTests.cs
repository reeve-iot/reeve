using AwesomeAssertions;
using NSubstitute;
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
    private readonly IMachineRunStore _machineRuns = Substitute.For<IMachineRunStore>();
    private readonly IBackendCluster _cluster = Substitute.For<IBackendCluster>();
    private readonly IWorkflowGrain _grain = Substitute.For<IWorkflowGrain>();
    private readonly Guid _workflowId = Guid.NewGuid();

    private WorkflowRunCanceller Canceller() => new(_machineRuns, _cluster);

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
    public async Task A_run_without_a_machine_row_is_not_found_without_asking_the_silo()
    {
        var result = await Canceller().CancelAsync(Guid.NewGuid(), null, CancellationToken.None);

        result.Outcome.Should().Be(WorkflowRunCancelOutcome.NotFound);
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
