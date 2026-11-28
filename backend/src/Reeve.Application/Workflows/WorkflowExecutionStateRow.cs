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
    public string? OwnedByReplicaId { get; init; }
    public DateTimeOffset LastTransitionUtc { get; init; }
    public DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; init; }
    public string? FailureReason { get; init; }
    public string? TriggerSource { get; init; }
    public int Version { get; init; }
    public string? PinnedVersionsJson { get; init; }

    public Guid? ParentExecutionId { get; init; }
}

public sealed record TransitionRequest
{
    public required Guid ExecutionId { get; init; }
    public required WorkflowExecutionStateStatus FromStatus { get; init; }
    public required WorkflowExecutionStateStatus ToStatus { get; init; }
    public required string CurrentBlockPath { get; init; }
    public required string VariablesJson { get; init; }
    public DateTimeOffset? WaitUntilUtc { get; init; }
    public string? WaitForEventKey { get; init; }
    public string? OwnedByReplicaId { get; init; }

    public string? ExpectedOwnedByReplicaId { get; init; }

    public string? ExpectedCurrentBlockPath { get; init; }

    public string? ExpectedWaitForEventKey { get; init; }

    public int? ExpectedVersion { get; init; }
}

public sealed class StateMismatchException(Guid executionId, WorkflowExecutionStateStatus expectedFrom, string actualStatus)
    : Exception($"CAS failed for execution {executionId}: expected status {expectedFrom} or a version this caller read; "
                + $"current status is '{actualStatus}'.")
{
    public Guid ExecutionId { get; } = executionId;
    public WorkflowExecutionStateStatus ExpectedFrom { get; } = expectedFrom;
    public string ActualStatus { get; } = actualStatus;
}
