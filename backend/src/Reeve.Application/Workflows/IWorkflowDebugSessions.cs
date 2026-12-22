namespace Reeve.Application.Workflows;

public sealed record WorkflowDebugSessionView(
    Guid Id,
    Guid WorkflowId,
    Guid? WorkflowExecutionLogId,
    Guid OwnerUserId,
    string BreakpointsJson,
    string? CurrentPauseNodeId,
    string Status,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset LastActivityUtc);

public sealed record WorkflowDebugSnapshotView(
    Guid Id,
    Guid DebugSessionId,
    string NodeId,
    DateTimeOffset CapturedAtUtc,
    string InputsJson,
    string? OutputsJson,
    string VariablesJson,
    string ExpressionEvalsJson);

public enum WorkflowDebugSessionCommand
{
    Step,
    Resume,
    Kill,
}

public enum WorkflowDebugAnswerOutcome
{
    Applied,
    NotFound,
    WrongState,
    NotHeld,
    Unconfirmed,
    NotEnded,
}

public sealed record WorkflowDebugSessionAnswer(WorkflowDebugAnswerOutcome Outcome, string? Status = null);

public abstract record WorkflowDebugStart
{
    private WorkflowDebugStart()
    {
    }

    public sealed record Started : WorkflowDebugStart;

    public sealed record Refused(string? Outcome, string? Reason) : WorkflowDebugStart;

    public sealed record AlreadyStarted(string Status) : WorkflowDebugStart;
}

public interface IWorkflowDebugSessions
{
    Task<WorkflowDebugSessionView> CreateAsync(
        Guid workflowId, Guid ownerUserId, IReadOnlyList<string> breakpointNodeIds, CancellationToken cancellationToken);

    Task<WorkflowDebugSessionView?> FindAsync(Guid sessionId, CancellationToken cancellationToken);

    Task<Guid?> OwnerAsync(Guid sessionId, CancellationToken cancellationToken);

    Task<IReadOnlyList<WorkflowDebugSnapshotView>> SnapshotsAsync(Guid sessionId, CancellationToken cancellationToken);

    Task<WorkflowDebugStart> StartAsync(
        WorkflowDebugSessionView session, IReadOnlyDictionary<string, object?>? inputs, CancellationToken cancellationToken);

    Task<WorkflowDebugSessionAnswer> CommandAsync(
        Guid sessionId, WorkflowDebugSessionCommand command, Guid? actorUserId, CancellationToken cancellationToken);

    Task<WorkflowDebugSessionAnswer> DeleteAsync(Guid sessionId, CancellationToken cancellationToken);

    Task SetBreakpointsAsync(Guid sessionId, IReadOnlyList<string> nodeIds, CancellationToken cancellationToken);
}
