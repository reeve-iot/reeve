using Orleans;

namespace Reeve.Infrastructure.Workflows.Debugging;

[GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowDebugSessionRecord")]
internal sealed record WorkflowDebugSessionRecord(
    [property: Id(0)] Guid Id,
    [property: Id(1)] Guid WorkflowId,
    [property: Id(2)] Guid? ExecutionId,
    [property: Id(3)] Guid OwnerUserId,
    [property: Id(4)] string BreakpointsJson,
    [property: Id(5)] string? PauseNodeId,
    [property: Id(6)] string Status,
    [property: Id(7)] DateTimeOffset CreatedAt,
    [property: Id(8)] DateTimeOffset LastActivity);

[GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowDebugSnapshotRecord")]
internal sealed record WorkflowDebugSnapshotRecord(
    [property: Id(0)] Guid Id,
    [property: Id(1)] Guid SessionId,
    [property: Id(2)] string NodeId,
    [property: Id(3)] DateTimeOffset CapturedAt,
    [property: Id(4)] string VariablesJson);

[GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowDebugPauseReport")]
internal sealed record WorkflowDebugPauseReport(
    [property: Id(0)] string NodeId,
    [property: Id(1)] DateTimeOffset Since,
    [property: Id(2)] DateTimeOffset OrphanDeadline,
    [property: Id(3)] string VariablesJson);

[GenerateSerializer, Alias("reeve.workflow.WorkflowDebugEnding")]
internal enum WorkflowDebugEnding
{
    Completed,
    Failed,
    Cancelled,
}

[GenerateSerializer, Alias("reeve.workflow.WorkflowDebugOrder")]
internal enum WorkflowDebugOrder
{
    Step,
    Resume,
    Kill,
}

[GenerateSerializer, Alias("reeve.workflow.WorkflowDebugReplyKind")]
internal enum WorkflowDebugReplyKind
{
    Applied,
    NotFound,
    WrongState,
    NotHeld,
    Unconfirmed,
}

[GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowDebugReply")]
internal sealed record WorkflowDebugReply(
    [property: Id(0)] WorkflowDebugReplyKind Kind,
    [property: Id(1)] string? Status = null);

[GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowDebugBegin")]
internal abstract record WorkflowDebugBegin
{
    private protected WorkflowDebugBegin()
    {
    }

    [GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowDebugBegin.Began")]
    internal sealed record Began : WorkflowDebugBegin;

    [GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowDebugBegin.Refused")]
    internal sealed record Refused([property: Id(0)] string Status) : WorkflowDebugBegin;

    [GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowDebugBegin.Unknown")]
    internal sealed record Unknown : WorkflowDebugBegin;
}

[GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowDebugAttach")]
internal abstract record WorkflowDebugAttach
{
    private protected WorkflowDebugAttach()
    {
    }

    [GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowDebugAttach.Attached")]
    internal sealed record Attached([property: Id(0)] string[] Breakpoints) : WorkflowDebugAttach;

    [GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowDebugAttach.Detached")]
    internal sealed record Detached : WorkflowDebugAttach;

    [GenerateSerializer, Immutable, Alias("reeve.workflow.WorkflowDebugAttach.Refused")]
    internal sealed record Refused : WorkflowDebugAttach;
}
