using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed record WorkflowStartCommand(Guid WorkflowId)
{
    public ReeveWorkflow.Abstractions.WorkflowFire? Fire { get; init; }

    public IReadOnlyDictionary<string, object?> Arguments { get; init; } = new Dictionary<string, object?>();

    public bool RecordLogEntries { get; init; }

    public IReadOnlyList<Guid> StartChain { get; init; } = [];

    public Guid? ParentExecutionId { get; init; }

    public Guid? DebugSessionId { get; init; }

    public bool Awaited { get; init; }

    public WorkflowStartKind Kind => (ParentExecutionId, Fire) switch
    {
        ({ }, _) => WorkflowStartKind.SubWorkflow,
        (null, { }) => WorkflowStartKind.Trigger,
        (null, null) => WorkflowStartKind.Manual,
    };

    public WorkflowStartRequest RequestFor(Guid versionId) => new(WorkflowId, versionId, Kind)
    {
        ParentExecutionId = ParentExecutionId,
        AutomationId = Fire?.AutomationId,
        TriggerId = Fire?.TriggerId,
        CallDepth = StartChain.Count,
    };
}
