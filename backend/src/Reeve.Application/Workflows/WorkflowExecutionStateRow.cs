namespace Reeve.Application.Workflows;

public enum WorkflowExecutionStateStatus
{
    Pending,
    Running,
    Sleeping,
    Waiting,
    Completed,
    Failed,
    Cancelled,
    Suspended
}

public sealed record WorkflowExecutionStateRow
{
    public Guid ExecutionId { get; init; }
    public Guid WorkflowId { get; init; }
    public int WorkflowVersion { get; init; }
    public WorkflowExecutionStateStatus Status { get; init; }
    public string CurrentBlockPath { get; init; } = string.Empty;
    public string VariablesJson { get; init; } = "{}";
    public DateTimeOffset? WaitUntilUtc { get; init; }
    public string? WaitForEventKey { get; init; }
    public DateTimeOffset LastTransitionUtc { get; init; }
    public DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; init; }
    public string? FailureReason { get; init; }
    public string? TriggerSource { get; init; }
    public int Version { get; init; }
    public string? PinnedVersionsJson { get; init; }

    public Guid? ParentExecutionId { get; init; }
}
