#pragma warning disable RWMACHINE001

using Microsoft.Extensions.Logging;
using Orleans;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Workloads.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Debugging;

internal sealed partial class WorkflowDebugSessionGrain(
    IMachineRunStore store,
    WorkflowDebugRecorder recorder,
    IApplicationClock clock,
    ILogger<WorkflowDebugSessionGrain> logger) : Grain, IWorkflowDebugSessionGrain
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    [SingleNodeState("Lives in the session's one activation. A lost activation loses the session, which answers as one that does not exist; a run that has not attached yet is cancelled when it asks, a held run stays held until the orphan timeout cancels it, and an attached run that is activated again goes on without its debugger.")]
    private WorkflowDebugSession? session;

    private Guid SessionId => this.GetPrimaryKey();

    private DateTimeOffset Now => clock.Time.GetUtcNow();

    public Task Create(Guid workflowId, Guid ownerUserId, string[] breakpointNodeIds)
    {
        var now = Now;
        session = new WorkflowDebugSession(SessionId, workflowId, ownerUserId, now);
        DelayDeactivation(Lifetime);
        return Record(session.Open(breakpointNodeIds, now));
    }

    public async Task<WorkflowDebugSessionRecord?> Get()
    {
        if (Held() is not { } held)
        {
            return null;
        }

        if (!held.Over && held.StartConfirmed)
        {
            await EndFromRowAsync(held);
        }

        return held.Describe();
    }

    public Task<Guid?> Owner() => Task.FromResult(Held()?.OwnerUserId);

    public Task<WorkflowDebugSnapshotRecord[]> Snapshots() => Task.FromResult(Held()?.Snapshots ?? []);

    public async Task<bool> SetBreakpoints(string[] nodeIds)
    {
        if (Held() is not { } held)
        {
            return false;
        }

        await Record(held.SetBreakpoints(nodeIds, Now));
        if (held is { Attached: true, Over: false })
        {
            await Run().SetBreakpoints(held.Breakpoints);
        }

        return true;
    }

    public async Task<WorkflowDebugReply> Command(WorkflowDebugOrder order, Guid? actorUserId)
    {
        if (Held() is not { } held)
        {
            return new WorkflowDebugReply(WorkflowDebugReplyKind.NotFound);
        }

        switch (order)
        {
            case WorkflowDebugOrder.Step or WorkflowDebugOrder.Resume:
                return await ReleaseAsync(held, order, actorUserId);
            case WorkflowDebugOrder.Kill:
                var killed = await KillAsync(held);
                if (killed.Kind == WorkflowDebugReplyKind.Applied)
                {
                    await Record(held.Killed(actorUserId));
                }

                return killed;
            default:
                throw new InvalidOperationException($"Unknown debugger command {order}.");
        }
    }

    public async Task<WorkflowDebugReply> Delete()
    {
        if (Held() is not { } held)
        {
            return new WorkflowDebugReply(WorkflowDebugReplyKind.NotFound);
        }

        if (!held.Over && held.State != WorkflowDebugState.Idle)
        {
            var killed = await KillAsync(held);
            if (killed.Kind == WorkflowDebugReplyKind.Unconfirmed)
            {
                return killed;
            }

            await Record(held.End(WorkflowDebugEnding.Cancelled, Now));
        }

        session = null;
        DeactivateOnIdle();
        return new WorkflowDebugReply(WorkflowDebugReplyKind.Applied);
    }

    public Task<WorkflowDebugBegin> Begin() =>
        Task.FromResult(Held() is { } held ? held.Begin(Now) : new WorkflowDebugBegin.Unknown());

    public Task<bool> Placed() => Task.FromResult(Held()?.ConfirmStart() ?? true);

    public Task NotStarted() =>
        Held() is { } held ? Record(held.End(WorkflowDebugEnding.Cancelled, Now)) : Task.CompletedTask;

    public async Task<WorkflowDebugAttach> Attach()
    {
        if (Held() is not { } held)
        {
            return new WorkflowDebugAttach.Refused();
        }

        var (answer, effects) = held.Attach(Now);
        await Record(effects);
        if (answer is WorkflowDebugAttach.Attached)
        {
            await Workflow(held).DebuggerAttached(SessionId);
        }

        return answer;
    }

    public Task Paused(WorkflowDebugPauseReport report) =>
        Held() is { } held ? Record(held.Pause(report, Now)) : Task.CompletedTask;

    public Task PauseEnded() => Held() is { } held ? Record(held.EndPause(Now)) : Task.CompletedTask;

    public Task NodeFinished(string nodeId, string outputsJson) =>
        Held() is { } held ? Record(held.Capture(nodeId, outputsJson, Now)) : Task.CompletedTask;

    public Task Ended(WorkflowDebugEnding ending, DateTimeOffset at) =>
        Held() is { } held ? Record(held.End(ending, at)) : Task.CompletedTask;

    public Task Detached() => Held() is { } held ? Record(held.Detach(Now)) : Task.CompletedTask;

    private WorkflowDebugSession? Held()
    {
        if (session is null)
        {
            DeactivateOnIdle();
        }
        else
        {
            DelayDeactivation(Lifetime);
        }

        return session;
    }

    private IWorkflowGrain Workflow(WorkflowDebugSession held) => GrainFactory.GetGrain<IWorkflowGrain>(held.WorkflowId);

    private IWorkflowRunGrain Run() => GrainFactory.GetGrain<IWorkflowRunGrain>(SessionId);

    private Task Record(IReadOnlyList<WorkflowDebugEffect> effects) => recorder.RecordAsync(SessionId, effects);

    private async Task<WorkflowDebugReply> ReleaseAsync(WorkflowDebugSession held, WorkflowDebugOrder order, Guid? actorUserId)
    {
        if (held.State != WorkflowDebugState.Paused)
        {
            return Reply(WorkflowDebugReplyKind.WrongState, held);
        }

        WorkflowRunDebugAnswer answer;
        try
        {
            answer = await Run().Debug(order == WorkflowDebugOrder.Step ? WorkflowRunDebugCommand.Step : WorkflowRunDebugCommand.Resume);
        }
        catch (Exception fault) when (fault is TimeoutException or OrleansException)
        {
            LogUnconfirmed(logger, fault, order, SessionId);
            return Reply(WorkflowDebugReplyKind.Unconfirmed, held);
        }

        switch (answer)
        {
            case WorkflowRunDebugAnswer.Released:
                var paused = Reply(WorkflowDebugReplyKind.Applied, held);
                await Record(held.Release(order, actorUserId, Now));
                return paused;
            case WorkflowRunDebugAnswer.NotPaused or WorkflowRunDebugAnswer.Expired:
                return Reply(WorkflowDebugReplyKind.WrongState, held);
            case WorkflowRunDebugAnswer.NotDebugged:
                await Record(held.Detach(Now));
                return Reply(WorkflowDebugReplyKind.NotHeld, held);
            default:
                throw new InvalidOperationException($"Unknown debugger answer {answer} of the run {SessionId}.");
        }
    }

    private async Task<WorkflowDebugReply> KillAsync(WorkflowDebugSession held)
    {
        if (held.Over || held.State == WorkflowDebugState.Idle)
        {
            return Reply(WorkflowDebugReplyKind.WrongState, held);
        }

        var before = Reply(WorkflowDebugReplyKind.Applied, held);
        WorkflowCancelAnswer cancellation;
        try
        {
            cancellation = await Workflow(held).Cancel(SessionId);
        }
        catch (Exception fault)
        {
            LogUnconfirmed(logger, fault, WorkflowDebugOrder.Kill, SessionId);
            return Reply(WorkflowDebugReplyKind.Unconfirmed, held);
        }

        switch (cancellation)
        {
            case WorkflowCancelAnswer.Cancelled:
                held.RequestKill();
                await Record(held.End(WorkflowDebugEnding.Cancelled, Now));
                return before;
            case WorkflowCancelAnswer.ForwardedToRun:
                held.RequestKill();
                return before;
            case WorkflowCancelAnswer.AlreadyFinished:
                await EndFromRowAsync(held);
                return Reply(WorkflowDebugReplyKind.WrongState, held);
            case WorkflowCancelAnswer.Missing:
                return await KillMissingAsync(held, before);
            default:
                throw new InvalidOperationException($"Unknown workflow cancel answer {cancellation}.");
        }
    }

    private async Task<WorkflowDebugReply> KillMissingAsync(WorkflowDebugSession held, WorkflowDebugReply applied)
    {
        var stored = held.StartConfirmed;
        if (!stored)
        {
            held.RequestKill();
        }

        await Record(held.End(WorkflowDebugEnding.Cancelled, Now));
        return stored ? Reply(WorkflowDebugReplyKind.WrongState, held) : applied;
    }

    private async Task EndFromRowAsync(WorkflowDebugSession held)
    {
        var row = (await store.FindAsync(SessionId))?.Row;
        if (row is null)
        {
            await Record(held.End(WorkflowDebugEnding.Cancelled, Now));
            return;
        }

        if (row.State == MachineRunState.Finished)
        {
            await Record(held.End(WorkflowDebugEndings.Of(row), row.FinishedAt ?? Now));
        }
    }

    private static WorkflowDebugReply Reply(WorkflowDebugReplyKind kind, WorkflowDebugSession held) =>
        new(kind, held.State.ToString());

    [LoggerMessage(Level = LogLevel.Warning, Message = "The debugger command {Order} of session {SessionId} was not confirmed; read the session.")]
    private static partial void LogUnconfirmed(ILogger logger, Exception exception, WorkflowDebugOrder order, Guid sessionId);
}
