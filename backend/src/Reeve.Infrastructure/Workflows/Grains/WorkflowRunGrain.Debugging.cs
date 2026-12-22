#pragma warning disable RWMACHINE001

using Microsoft.Extensions.Logging;
using Orleans;
using Reeve.Infrastructure.Workflows.Debugging;
using Reeve.Workloads.Abstractions;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowRunGrain
{
    [SingleNodeState("Lives in the run's one activation, next to the kernel's debug state. A lost activation loses it and the run goes on without a debugger.")]
    private WorkflowRunDebugger? debugger;

    private bool attachAsked;

    private bool Debugged => debugger is { Active: true };

    public Task<WorkflowRunDebugAnswer> Debug(WorkflowRunDebugCommand command)
    {
        if (run is not { } open)
        {
            DeactivateOnIdle();
            return Task.FromResult(WorkflowRunDebugAnswer.NotDebugged);
        }

        if (!Debugged)
        {
            return Task.FromResult(WorkflowRunDebugAnswer.NotDebugged);
        }

        var (result, signal) = open.Command(command switch
        {
            WorkflowRunDebugCommand.Step => MachineDebugCommand.Step,
            WorkflowRunDebugCommand.Resume => MachineDebugCommand.Resume,
            _ => throw new InvalidOperationException($"Unknown debugger command {command}."),
        });
        Follow(signal, StepNow);
        return Task.FromResult(result switch
        {
            MachineDebugCommandResult.Applied => WorkflowRunDebugAnswer.Released,
            MachineDebugCommandResult.WrongState => WorkflowRunDebugAnswer.NotPaused,
            MachineDebugCommandResult.Expired => WorkflowRunDebugAnswer.Expired,
            _ => throw new InvalidOperationException($"The kernel answered {command} with {result.GetType().Name}."),
        });
    }

    public Task SetBreakpoints(string[] nodeIds)
    {
        if (run is not { } open)
        {
            DeactivateOnIdle();
            return Task.CompletedTask;
        }

        Follow(open.SetBreakpoints(nodeIds), StepNow);
        return Task.CompletedTask;
    }

    private async Task AttachOrCancelAsync(IWorkflowRunKernel open)
    {
        if (!await AttachAsync(open) && run == open)
        {
            CancelOpen(open);
        }
    }

    private async Task<bool> AttachAsync(IWorkflowRunKernel open)
    {
        attachAsked = true;
        try
        {
            var session = GrainFactory.GetGrain<IWorkflowDebugSessionGrain>(ExecutionId);
            switch (await session.Attach())
            {
                case WorkflowDebugAttach.Attached attached:
                    var attaching = new WorkflowRunDebugger(session, ExecutionId, logger);
                    Follow(open.BeginDebug(attached.Breakpoints, attaching), StepNow);
                    debugger = attaching;
                    return true;
                case WorkflowDebugAttach.Detached:
                    return true;
                case WorkflowDebugAttach.Refused:
                    LogDebuggerRefused(logger, ExecutionId);
                    return false;
                case var answer:
                    throw new InvalidOperationException($"Unknown debugger attach answer {answer}.");
            }
        }
        catch (Exception exception)
        {
            LogDebuggerUnreachable(logger, exception, ExecutionId);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The debug session of the workflow run {ExecutionId} ended or is gone before the run started; the run is cancelled.")]
    private static partial void LogDebuggerRefused(ILogger logger, Guid executionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The debug session of the workflow run {ExecutionId} could not be asked to attach; the run is cancelled.")]
    private static partial void LogDebuggerUnreachable(ILogger logger, Exception exception, Guid executionId);
}
