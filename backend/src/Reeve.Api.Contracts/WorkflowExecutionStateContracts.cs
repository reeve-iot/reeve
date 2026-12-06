namespace Reeve.Contracts;

/// <summary>Summary response for the execution list view.</summary>
public sealed record WorkflowExecutionSummaryResponse(
    Guid ExecutionId,
    Guid WorkflowId,
    int WorkflowVersion,
    string Status,
    string CurrentBlockPath,
    string? TriggerSource,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    DateTimeOffset LastTransitionUtc,
    DateTimeOffset? WaitUntilUtc,
    string? WaitForEventKey,
    string? FailureReason);

/// <summary>A workflow's runs in progress, newest first, and whether more are running than are listed.</summary>
public sealed record WorkflowActiveRunsResponse(
    IReadOnlyList<WorkflowExecutionSummaryResponse> Runs,
    bool MoreRunning);

/// <summary>Detail response for the execution-state store, replica ownership and version included. Not
/// "...DetailResponse": ReeveWorkflow.Abstractions owns that short name, and a shared OpenAPI schema id 500s.</summary>
public sealed record WorkflowExecutionStateDetailResponse(
    Guid ExecutionId,
    Guid WorkflowId,
    int WorkflowVersion,
    string Status,
    string CurrentBlockPath,
    string? TriggerSource,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    DateTimeOffset LastTransitionUtc,
    DateTimeOffset? WaitUntilUtc,
    string? WaitForEventKey,
    string? FailureReason,
    string? OwnedByReplicaId,
    int Version);
