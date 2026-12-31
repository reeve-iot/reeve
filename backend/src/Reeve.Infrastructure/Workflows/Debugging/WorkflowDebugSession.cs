using System.Text.Json;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows.Debugging;

internal enum WorkflowDebugState
{
    Idle,
    Bound,
    Running,
    Paused,
    Completed,
    Failed,
    Cancelled,
}

internal sealed class WorkflowDebugSession(Guid id, Guid workflowId, Guid ownerUserId, DateTimeOffset createdAt)
{
    public const int SnapshotCapacity = 50;

    private readonly Queue<WorkflowDebugSnapshotRecord> snapshots = new();
    private string[] breakpoints = [];
    private DateTimeOffset lastActivity = createdAt;
    private WorkflowDebugPauseReport? pause;
    private (string FromNodeId, Guid ActorUserId)? step;
    private bool everAttached;
    private bool orphaned;
    private bool killRequested;

    private DateTimeOffset CreatedAt { get; } = createdAt;

    public Guid WorkflowId => workflowId;

    public Guid OwnerUserId => ownerUserId;

    public WorkflowDebugState State { get; private set; } = WorkflowDebugState.Idle;

    public bool Attached { get; private set; }

    public bool StartConfirmed { get; private set; }

    public bool Over => State is WorkflowDebugState.Completed or WorkflowDebugState.Failed or WorkflowDebugState.Cancelled;

    public string[] Breakpoints => breakpoints;

    public WorkflowDebugSnapshotRecord[] Snapshots => [.. snapshots];

    public WorkflowDebugSessionRecord Describe() => new(
        id,
        workflowId,
        State is WorkflowDebugState.Idle or WorkflowDebugState.Bound ? null : id,
        ownerUserId,
        JsonSerializer.Serialize(breakpoints),
        pause?.NodeId,
        State.ToString(),
        CreatedAt,
        lastActivity);

    public IReadOnlyList<WorkflowDebugEffect> Open(string[] nodeIds, DateTimeOffset now)
    {
        var started = new WorkflowDebugEffect.Audited(
            WorkflowAuditEventKinds.DebugSessionStarted, ownerUserId, workflowId, new { workflowId, sessionId = id });
        return nodeIds.Length == 0 ? [started] : [started, .. SetBreakpoints(nodeIds, now)];
    }

    public IReadOnlyList<WorkflowDebugEffect> SetBreakpoints(string[] nodeIds, DateTimeOffset now)
    {
        breakpoints = [.. nodeIds.Where(node => !string.IsNullOrEmpty(node))];
        lastActivity = now;
        return
        [
            new WorkflowDebugEffect.Audited(
                WorkflowAuditEventKinds.DebugBreakpointSet, ownerUserId, id, new { sessionId = id, nodeIds }),
        ];
    }

    public WorkflowDebugBegin Begin(DateTimeOffset now)
    {
        if (State != WorkflowDebugState.Idle)
        {
            return new WorkflowDebugBegin.Refused(State.ToString());
        }

        Move(WorkflowDebugState.Bound, now);
        return new WorkflowDebugBegin.Began();
    }

    public bool ConfirmStart()
    {
        StartConfirmed = true;
        return Over;
    }

    public (WorkflowDebugAttach Answer, IReadOnlyList<WorkflowDebugEffect> Effects) Attach(DateTimeOffset now)
    {
        if (everAttached)
        {
            return (new WorkflowDebugAttach.Detached(), Detach(now));
        }

        if (State != WorkflowDebugState.Bound)
        {
            return (new WorkflowDebugAttach.Refused(), []);
        }

        everAttached = true;
        Attached = true;
        Move(WorkflowDebugState.Running, now);
        return (new WorkflowDebugAttach.Attached(breakpoints), []);
    }

    public IReadOnlyList<WorkflowDebugEffect> Pause(WorkflowDebugPauseReport report, DateTimeOffset now)
    {
        if (Over || !Attached)
        {
            return [];
        }

        pause = report;
        Move(WorkflowDebugState.Paused, now);
        var snapshot = new WorkflowDebugSnapshotRecord(Guid.NewGuid(), id, report.NodeId, report.Since, report.VariablesJson);
        Keep(snapshot);
        var paused = new WorkflowDebugEffect.Paused(snapshot);
        if (step is not { } stepped)
        {
            return [paused];
        }

        step = null;
        return
        [
            paused,
            new WorkflowDebugEffect.Audited(
                WorkflowAuditEventKinds.DebugStep, stepped.ActorUserId, id,
                new { sessionId = id, fromNodeId = stepped.FromNodeId, toNodeId = report.NodeId }),
        ];
    }

    public IReadOnlyList<WorkflowDebugEffect> EndPause(DateTimeOffset now)
    {
        if (State != WorkflowDebugState.Paused)
        {
            return [];
        }

        var lasted = ClosePause(now);
        Move(WorkflowDebugState.Running, now);
        return [.. lasted, new WorkflowDebugEffect.Resumed()];
    }

    public IReadOnlyList<WorkflowDebugEffect> Release(WorkflowDebugOrder order, Guid? actorUserId, DateTimeOffset now)
    {
        if (pause is not { } held)
        {
            return [];
        }

        var actor = actorUserId ?? ownerUserId;
        var released = EndPause(now);
        switch (order)
        {
            case WorkflowDebugOrder.Step:
                step = (held.NodeId, actor);
                return released;
            case WorkflowDebugOrder.Resume:
                return
                [
                    .. released,
                    new WorkflowDebugEffect.Audited(
                        WorkflowAuditEventKinds.DebugResumed, actor, id, new { sessionId = id, actorUserId = actor }),
                ];
            default:
                throw new InvalidOperationException($"The debugger command {order} releases no pause.");
        }
    }

    public IReadOnlyList<WorkflowDebugEffect> Capture(string nodeId, string outputsJson, DateTimeOffset now)
    {
        if (Over)
        {
            return [];
        }

        lastActivity = now;
        return [new WorkflowDebugEffect.Captured(nodeId, outputsJson)];
    }

    public IReadOnlyList<WorkflowDebugEffect> Detach(DateTimeOffset now)
    {
        Attached = false;
        step = null;
        return EndPause(now);
    }

    public void RequestKill() => killRequested = true;

    public IReadOnlyList<WorkflowDebugEffect> Killed(Guid? actorUserId)
    {
        var actor = actorUserId ?? ownerUserId;
        return
        [
            new WorkflowDebugEffect.Audited(
                WorkflowAuditEventKinds.DebugKilled, actor, id,
                new { sessionId = id, actorUserId = actor, reason = "user_initiated_kill" }),
        ];
    }

    public IReadOnlyList<WorkflowDebugEffect> End(WorkflowDebugEnding ending, DateTimeOffset at)
    {
        if (Over)
        {
            return [];
        }

        orphaned = pause is { } held && at >= held.OrphanDeadline;
        var lasted = ClosePause(at);
        Move(StateOf(ending), at);
        return [.. lasted, new WorkflowDebugEffect.Completed(State.ToString()), new WorkflowDebugEffect.Ended(Outcome())];
    }

    private IReadOnlyList<WorkflowDebugEffect> ClosePause(DateTimeOffset now)
    {
        if (pause is not { } held)
        {
            return [];
        }

        pause = null;
        return [new WorkflowDebugEffect.PauseLasted(now - held.Since)];
    }

    private static WorkflowDebugState StateOf(WorkflowDebugEnding ending) => ending switch
    {
        WorkflowDebugEnding.Completed => WorkflowDebugState.Completed,
        WorkflowDebugEnding.Failed => WorkflowDebugState.Failed,
        WorkflowDebugEnding.Cancelled => WorkflowDebugState.Cancelled,
        _ => throw new InvalidOperationException($"Unknown debugged run ending {ending}."),
    };

    private string Outcome() => (State, killRequested, orphaned) switch
    {
        (WorkflowDebugState.Completed, _, _) => WorkflowDebugSessionOutcomes.Completed,
        (WorkflowDebugState.Failed, _, _) => WorkflowDebugSessionOutcomes.Failed,
        (WorkflowDebugState.Cancelled, true, _) => WorkflowDebugSessionOutcomes.Killed,
        (WorkflowDebugState.Cancelled, false, true) => WorkflowDebugSessionOutcomes.Abandoned,
        (WorkflowDebugState.Cancelled, false, false) => WorkflowDebugSessionOutcomes.Cancelled,
        _ => throw new InvalidOperationException($"The debug session {id} has no outcome while {State}."),
    };

    private void Move(WorkflowDebugState state, DateTimeOffset now)
    {
        State = state;
        lastActivity = now;
    }

    private void Keep(WorkflowDebugSnapshotRecord snapshot)
    {
        snapshots.Enqueue(snapshot);
        if (snapshots.Count > SnapshotCapacity)
        {
            snapshots.Dequeue();
        }
    }
}
