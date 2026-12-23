namespace Reeve.Infrastructure.Workflows.Debugging;

internal abstract record WorkflowDebugEffect
{
    private WorkflowDebugEffect()
    {
    }

    public sealed record Paused(WorkflowDebugSnapshotRecord Snapshot) : WorkflowDebugEffect;

    public sealed record Captured(string NodeId, string OutputsJson) : WorkflowDebugEffect;

    public sealed record Resumed : WorkflowDebugEffect;

    public sealed record Completed(string Status) : WorkflowDebugEffect;

    public sealed record PauseLasted(TimeSpan Duration) : WorkflowDebugEffect;

    public sealed record Ended(string Outcome) : WorkflowDebugEffect;

    public sealed record Audited(string Kind, Guid ActorUserId, Guid SubjectId, object Data) : WorkflowDebugEffect;
}
