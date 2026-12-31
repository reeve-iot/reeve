using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orleans;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Starts;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Hosting.Defaults;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;

namespace Reeve.Infrastructure.Tests.Workflows.Starts;

public sealed class WorkflowCallsFaultTests
{
    private readonly IWorkflowStarts starts = Substitute.For<IWorkflowStarts>();
    private readonly IBackendCluster cluster = Substitute.For<IBackendCluster>();
    private readonly IGrainFactory grains = Substitute.For<IGrainFactory>();
    private readonly IWorkflowRunGrain runGrain = Substitute.For<IWorkflowRunGrain>();
    private readonly IWorkflowGrain workflowGrain = Substitute.For<IWorkflowGrain>();
    private readonly IMachineRunStore store = Substitute.For<IMachineRunStore>();
    private readonly Guid workflowId = Guid.NewGuid();
    private readonly Guid runId = Guid.NewGuid();

    public WorkflowCallsFaultTests()
    {
        cluster.Grains.Returns(grains);
        grains.GetGrain<IWorkflowRunGrain>(runId).Returns(runGrain);
        grains.GetGrain<IWorkflowGrain>(workflowId).Returns(workflowGrain);
    }

    [Fact]
    public async Task A_wait_that_fails_answers_from_the_row_of_a_finished_run()
    {
        await StartedAsync();
        runGrain.Settled(Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException());
        Stored(MachineRunState.Finished, MachineRunOutcome.Cancelled);

        var result = await CallAsync();

        result.Should().Be(new WorkflowCallResult.Cancelled(runId));
    }

    [Fact]
    public async Task A_wait_that_fails_for_a_run_still_going_says_the_outcome_is_lost_and_does_not_ask_again()
    {
        await StartedAsync();
        runGrain.Settled(Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException());
        Stored(MachineRunState.Running, null);

        var call = () => CallAsync();

        var lost = (await call.Should().ThrowAsync<WorkflowOutcomeLostException>()).Which;
        lost.ExecutionId.Should().Be(runId);
        lost.WorkflowId.Should().Be(workflowId);
        await runGrain.Received(1).Settled(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_that_goes_away_cancels_the_run_only_when_the_call_says_so(bool cancelsRun)
    {
        await StartedAsync();
        using var caller = new CancellationTokenSource();
        runGrain.Settled(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await caller.CancelAsync();
            throw new OperationCanceledException(caller.Token);
#pragma warning disable CS0162
            return WorkflowRunSettling.Moved;
#pragma warning restore CS0162
        });

        var call = () => CallAsync(cancelsRun, caller.Token);

        await call.Should().ThrowAsync<OperationCanceledException>();
        await workflowGrain.Received(cancelsRun ? 1 : 0).Cancel(runId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_host_that_stops_ends_the_wait_with_a_lost_outcome_and_leaves_the_run(bool queued, bool callerGoesToo)
    {
        await StartedAsync(queued ? new WorkflowStartResult.Queued(runId) : null);
        using var stopping = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workflowGrain.Placed(runId, Arg.Any<CancellationToken>()).Returns(given =>
        {
            waiting.TrySetResult();
            return new TaskCompletionSource<WorkflowStartAnswer>().Task.WaitAsync(given.Arg<CancellationToken>());
        });
        runGrain.Settled(Arg.Any<CancellationToken>()).Returns(given =>
        {
            waiting.TrySetResult();
            return new TaskCompletionSource<WorkflowRunSettling>().Task.WaitAsync(given.Arg<CancellationToken>());
        });

        var call = Calls().CallAsync(
            new WorkflowCall(new WorkflowStartCommand(workflowId)) { CancelsRun = true, HostStopping = stopping.Token }, caller.Token);
        await waiting.Task;
        await stopping.CancelAsync();
        if (callerGoesToo)
            await caller.CancelAsync();

        var lost = (await FluentActions.Awaiting(() => call).Should().ThrowAsync<WorkflowOutcomeLostException>()).Which;
        lost.ExecutionId.Should().Be(runId);
        await workflowGrain.DidNotReceive().Cancel(runId);
    }

    [Fact]
    public async Task A_replica_that_cannot_say_how_the_run_ended_leaves_the_caller_to_read_the_row()
    {
        await StartedAsync();
        runGrain.Settled(Arg.Any<CancellationToken>()).Returns(WorkflowRunSettling.Finished);
        runGrain.Ended().ThrowsAsync(new TimeoutException("an earlier build does not know the call"));
        Stored(MachineRunState.Finished, MachineRunOutcome.Cancelled);

        var result = await CallAsync();

        result.Should().Be(new WorkflowCallResult.Cancelled(runId));
    }

    [Fact]
    public async Task A_run_that_moved_is_asked_again_and_only_the_first_ask_waits_for_its_run_message()
    {
        await StartedAsync();
        var asks = new List<bool?>();
        runGrain.Settled(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            asks.Add(WorkflowRunAwaitedMark.Take());
            return asks.Count < 3 ? WorkflowRunSettling.Moved : WorkflowRunSettling.Parked;
        });

        var result = await CallAsync();

        result.Should().Be(new WorkflowCallResult.Parked(runId));
        asks.Should().Equal(true, false, false);
        await starts.Received(1).StartWithProgramAsync(
            Arg.Is<WorkflowStartCommand>(command => command.Awaited), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_row_that_cannot_be_read_after_the_run_finished_says_the_outcome_is_lost()
    {
        await StartedAsync();
        runGrain.Settled(Arg.Any<CancellationToken>()).Returns(WorkflowRunSettling.Finished);
        var unread = new TimeoutException("the row");
        store.FindAsync(runId, Arg.Any<CancellationToken>()).ThrowsAsync(unread);

        var call = () => CallAsync();

        var lost = (await call.Should().ThrowAsync<WorkflowOutcomeLostException>()).Which;
        lost.ExecutionId.Should().Be(runId);
        lost.InnerException.Should().BeSameAs(unread);
    }

    [Fact]
    public async Task A_wait_and_a_row_read_that_both_fail_say_the_outcome_is_lost_with_both_faults()
    {
        await StartedAsync();
        var fault = new TimeoutException("the wait");
        var unread = new TimeoutException("the row");
        runGrain.Settled(Arg.Any<CancellationToken>()).ThrowsAsync(fault);
        store.FindAsync(runId, Arg.Any<CancellationToken>()).ThrowsAsync(unread);

        var call = () => CallAsync();

        var lost = (await call.Should().ThrowAsync<WorkflowOutcomeLostException>()).Which;
        lost.InnerException.Should().BeOfType<AggregateException>()
            .Which.InnerExceptions.Should().Equal(fault, unread);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_that_goes_away_while_admit_fails_cancels_the_run_only_when_the_call_says_so(bool cancelsRun)
    {
        using var caller = new CancellationTokenSource();
        starts.StartWithProgramAsync(Arg.Any<WorkflowStartCommand>(), Arg.Any<CancellationToken>())
            .Returns<Task<WorkflowStartedProgram>>(async _ =>
            {
                await caller.CancelAsync();
                throw WorkflowStartUnansweredException.OutcomeUnknown(workflowId, runId, new TimeoutException());
            });

        var call = () => CallAsync(cancelsRun, caller.Token);

        await call.Should().ThrowAsync<OperationCanceledException>();
        await workflowGrain.Received(cancelsRun ? 1 : 0).Cancel(runId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_that_goes_away_while_the_run_is_queued_cancels_it_only_when_the_call_says_so(bool cancelsRun)
    {
        await StartedAsync(new WorkflowStartResult.Queued(runId));
        using var caller = new CancellationTokenSource();
        workflowGrain.Placed(runId, Arg.Any<CancellationToken>())
            .Returns<Task<WorkflowStartAnswer>>(async _ =>
            {
                await caller.CancelAsync();
                throw new OperationCanceledException(caller.Token);
            });

        var call = () => CallAsync(cancelsRun, caller.Token);

        await call.Should().ThrowAsync<OperationCanceledException>();
        await workflowGrain.Received(cancelsRun ? 1 : 0).Cancel(runId);
    }

    [Fact]
    public async Task A_queued_run_the_workflow_no_longer_holds_is_gone()
    {
        await StartedAsync(new WorkflowStartResult.Queued(runId));
        workflowGrain.Placed(runId, Arg.Any<CancellationToken>()).Returns(new WorkflowStartAnswer.Missing());

        var call = () => CallAsync();

        var gone = (await call.Should().ThrowAsync<WorkflowStartUnansweredException>()).Which;
        gone.Kind.Should().Be(WorkflowStartUnansweredKind.RunGone);
        gone.ExecutionId.Should().Be(runId);
    }

    private async Task StartedAsync(WorkflowStartResult? result = null)
    {
        var blocks = new RegisteredWorkflowBlocks([new RecordingBlock(new RecordingLedger(), idempotent: true)]);
        var linked = await MachineCompiledWorkflow
            .Compile(
                MachineGraphs.Chain(new GraphStep("a", RecordingBlock.DefaultTypeId)),
                new CatalogueBlockShapeSource(blocks),
                CanvasSignature.Empty)
            .LinkStartAsync(
                MachineLinkGates.AllowAll,
                new MachineLinkStartChecks(blocks, new WorkflowGraphExecutorOptions(), TimeProvider.System.GetUtcNow()),
                CancellationToken.None);
        starts.StartWithProgramAsync(Arg.Any<WorkflowStartCommand>(), Arg.Any<CancellationToken>())
            .Returns(new WorkflowStartedProgram(result ?? new WorkflowStartResult.Started(runId), linked.Program));
    }

    private void Stored(MachineRunState state, MachineRunOutcome? outcome) =>
        store.FindAsync(runId, Arg.Any<CancellationToken>()).Returns(new MachineRunSnapshot(
            new MachineRunRow(
                runId, workflowId, state, null, outcome, 1, 0, 1, Guid.NewGuid(), null,
                WorkflowStartKind.Manual, WorkflowTraceMode.Full, true, DateTimeOffset.UnixEpoch, null,
                outcome is null ? null : DateTimeOffset.UnixEpoch),
            [], "{}"));

    private WorkflowCalls Calls() =>
        new(starts, cluster, store, null!, TimeProvider.System, NullLogger<WorkflowCalls>.Instance);

    private Task<WorkflowCallResult> CallAsync(bool cancelsRun = false, CancellationToken cancellationToken = default) =>
        Calls()
            .CallAsync(
                new WorkflowCall(new WorkflowStartCommand(workflowId)) { CancelsRun = cancelsRun }, cancellationToken);
}
