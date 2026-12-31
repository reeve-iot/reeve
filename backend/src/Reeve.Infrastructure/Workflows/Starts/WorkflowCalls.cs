using Microsoft.Extensions.Logging;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed partial class WorkflowCalls(
    IWorkflowStarts starts,
    IBackendCluster cluster,
    IMachineRunStore store,
    MachineLeafRunner runner,
    TimeProvider time,
    ILogger<WorkflowCalls> logger) : IWorkflowCalls
{
    public async Task<WorkflowCallResult> CallAsync(WorkflowCall call, CancellationToken cancellationToken)
    {
        WorkflowStartedProgram started;
        try
        {
            started = await starts.StartWithProgramAsync(call.Command with { Awaited = true }, cancellationToken);
        }
        catch (WorkflowStartUnansweredException unanswered)
            when (cancellationToken.IsCancellationRequested && unanswered.Kind == WorkflowStartUnansweredKind.Undecided)
        {
            if (call.HostStopping.IsCancellationRequested)
            {
                throw new WorkflowOutcomeLostException(call.Command.WorkflowId, unanswered.ExecutionId, unanswered);
            }

            await LeaveAsync(call, unanswered.ExecutionId);
            throw new OperationCanceledException(cancellationToken);
        }

        return started.Result switch
        {
            WorkflowStartResult.NotStarted refused => new WorkflowCallResult.NotStarted(refused.Outcome, refused.Reason),
            WorkflowStartResult.Started run =>
                await FollowAsync(call, run.ExecutionId, ProgramOf(started), waitsForPlace: false, cancellationToken),
            WorkflowStartResult.Queued run =>
                await FollowAsync(call, run.ExecutionId, ProgramOf(started), waitsForPlace: true, cancellationToken),
            WorkflowStartResult.RestartPending run =>
                await FollowAsync(call, run.ExecutionId, ProgramOf(started), waitsForPlace: true, cancellationToken),
            _ => throw new InvalidOperationException($"Unknown workflow start result {started.Result}."),
        };
    }

    private static MachineProgram ProgramOf(WorkflowStartedProgram started) =>
        started.Program ?? throw new InvalidOperationException($"The start {started.Result} came without its program.");

    private async Task<WorkflowCallResult> FollowAsync(
        WorkflowCall call, Guid executionId, MachineProgram program, bool waitsForPlace, CancellationToken cancellationToken)
    {
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, call.HostStopping);
        try
        {
            ends.Token.ThrowIfCancellationRequested();
            if (waitsForPlace && await PlaceAsync(call.Command.WorkflowId, executionId, program, ends.Token) is { } ended)
            {
                return ended;
            }

            return await SettleAsync(call.Command.WorkflowId, executionId, program, ends.Token);
        }
        catch (Exception fault) when (call.HostStopping.IsCancellationRequested)
        {
            throw new WorkflowOutcomeLostException(call.Command.WorkflowId, executionId, fault);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            await LeaveAsync(call, executionId);
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private async Task<WorkflowCallResult?> PlaceAsync(
        Guid workflowId, Guid executionId, MachineProgram program, CancellationToken cancellationToken)
    {
        WorkflowStartAnswer answer;
        try
        {
            answer = await cluster.Grains.GetGrain<IWorkflowGrain>(workflowId).Placed(executionId, cancellationToken);
        }
        catch (Exception fault) when (!cancellationToken.IsCancellationRequested)
        {
            return await AfterFaultAsync(workflowId, executionId, program, fault);
        }

        return answer switch
        {
            WorkflowStartAnswer.Started => null,
            WorkflowStartAnswer.Refused refused => new WorkflowCallResult.NotStarted(refused.Outcome, refused.Reason),
            WorkflowStartAnswer.Cancelled => new WorkflowCallResult.Cancelled(executionId),
            WorkflowStartAnswer.Missing => throw WorkflowStartUnansweredException.RunGone(workflowId, executionId),
            _ => throw new InvalidOperationException($"Unknown workflow place answer {answer}."),
        };
    }

    private async Task<WorkflowCallResult> SettleAsync(
        Guid workflowId, Guid executionId, MachineProgram program, CancellationToken cancellationToken)
    {
        WorkflowRunSettling settling;
        try
        {
            var run = cluster.Grains.GetGrain<IWorkflowRunGrain>(executionId);
            settling = await AskAsync(run, runOnItsWay: true, cancellationToken);
            while (settling == WorkflowRunSettling.Moved)
            {
                settling = await AskAsync(run, runOnItsWay: false, cancellationToken);
            }
        }
        catch (Exception fault) when (!cancellationToken.IsCancellationRequested)
        {
            return await AfterFaultAsync(workflowId, executionId, program, fault);
        }

        return settling switch
        {
            WorkflowRunSettling.Finished =>
                await FinishedOutcomeAsync(workflowId, executionId, program, cancellationToken),
            WorkflowRunSettling.Parked => new WorkflowCallResult.Parked(executionId),
            WorkflowRunSettling.Missing => throw new WorkflowOutcomeLostException(workflowId, executionId, null),
            _ => throw new InvalidOperationException($"Unknown run settling {settling}."),
        };
    }

    private static async Task<WorkflowRunSettling> AskAsync(
        IWorkflowRunGrain run, bool runOnItsWay, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WorkflowRunAwaitedMark.Set(runOnItsWay);
        return await run.Settled(cancellationToken);
    }

    private async Task<WorkflowRunEnding?> EndingAsync(Guid workflowId, Guid executionId, CancellationToken cancellationToken)
    {
        try
        {
            return await cluster.Grains.GetGrain<IWorkflowRunGrain>(executionId).Ended().WaitAsync(cancellationToken);
        }
        catch (Exception fault) when (!cancellationToken.IsCancellationRequested)
        {
            LogEndingNotHeld(logger, fault, workflowId, executionId);
            return null;
        }
    }

    private async Task<WorkflowCallResult> FinishedOutcomeAsync(
        Guid workflowId, Guid executionId, MachineProgram program, CancellationToken cancellationToken)
    {
        if (await EndingAsync(workflowId, executionId, cancellationToken) is { } ending)
        {
            return OutcomeOf(program, executionId, ending.Image);
        }

        MachineRunSnapshot? snapshot;
        try
        {
            snapshot = await store.FindAsync(executionId, cancellationToken);
        }
        catch (Exception unread) when (!cancellationToken.IsCancellationRequested)
        {
            throw new WorkflowOutcomeLostException(workflowId, executionId, unread);
        }

        return snapshot is { Row.State: MachineRunState.Finished }
            ? OutcomeOf(program, snapshot)
            : throw new WorkflowOutcomeLostException(workflowId, executionId, null);
    }

    private async Task<WorkflowCallResult> AfterFaultAsync(
        Guid workflowId, Guid executionId, MachineProgram program, Exception fault)
    {
        MachineRunSnapshot? snapshot;
        try
        {
            snapshot = await store.FindAsync(executionId);
        }
        catch (Exception unread)
        {
            throw new WorkflowOutcomeLostException(workflowId, executionId, new AggregateException(fault, unread));
        }

        return snapshot is { Row.State: MachineRunState.Finished }
            ? OutcomeOf(program, snapshot)
            : throw new WorkflowOutcomeLostException(workflowId, executionId, fault);
    }

    private WorkflowCallResult OutcomeOf(MachineProgram program, MachineRunSnapshot snapshot)
    {
        var executionId = snapshot.Row.ExecutionId;
        if (snapshot.Row is { Outcome: MachineRunOutcome.Cancelled, GrantedAt: null })
        {
            return new WorkflowCallResult.Cancelled(executionId);
        }

        return OutcomeOf(program, executionId, snapshot.Image);
    }

    private WorkflowCallResult OutcomeOf(MachineProgram program, Guid executionId, byte[] image)
    {
        var action = MachineCore.Decide(
            program, runner.PolicyFor(program), RunImageSerializer.Deserialize(image), time.GetUtcNow());
        return action is Finished finished
            ? finished.Outcome switch
            {
                MachineOutcome.Completed completed => new WorkflowCallResult.Completed(
                    executionId, RunImageValues.ReadRunOutputs(program, completed.Outputs)),
                MachineOutcome.Failed failed => new WorkflowCallResult.Failed(executionId, failed.Failure),
                MachineOutcome.TimedOut timedOut => new WorkflowCallResult.TimedOut(executionId, timedOut.TimeoutSeconds),
                MachineOutcome.Cancelled => new WorkflowCallResult.Cancelled(executionId),
                _ => throw new InvalidOperationException($"Unknown run outcome {finished.Outcome}."),
            }
            : throw new InvalidOperationException($"Run {executionId} is finished, and its image has not ended.");
    }

    private async Task LeaveAsync(WorkflowCall call, Guid executionId)
    {
        if (!call.CancelsRun)
        {
            return;
        }

        try
        {
            await cluster.Grains.GetGrain<IWorkflowGrain>(call.Command.WorkflowId).Cancel(executionId);
        }
        catch (Exception fault)
        {
            LogCancelNotSent(logger, fault, call.Command.WorkflowId, executionId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Workflow {WorkflowId}: run {ExecutionId} finished, and its grain did not say how. The outcome is read from the stored run.")]
    private static partial void LogEndingNotHeld(ILogger logger, Exception exception, Guid workflowId, Guid executionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workflow {WorkflowId}: the caller of run {ExecutionId} went away and the run could not be told to cancel. Cancel it from its history.")]
    private static partial void LogCancelNotSent(ILogger logger, Exception exception, Guid workflowId, Guid executionId);
}
