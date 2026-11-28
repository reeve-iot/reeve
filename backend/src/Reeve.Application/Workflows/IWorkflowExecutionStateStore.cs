namespace Reeve.Application.Workflows;

public interface IWorkflowExecutionStateStore
{
    Task<Guid> BeginAsync(
        Guid workflowId,
        int workflowVersion,
        string variablesJson,
        string? triggerSource,
        string? ownedByReplicaId,
        string? pinnedVersionsJson = null,
        Guid? parentExecutionId = null,
        CancellationToken cancellationToken = default);

    Task TransitionAsync(TransitionRequest request, CancellationToken cancellationToken = default);

    Task CompleteAsync(
        Guid executionId,
        WorkflowExecutionStateStatus terminalStatus,
        string? failureReason = null,
        int? expectedVersion = null,
        CancellationToken cancellationToken = default);

    Task<bool> CompleteIfOwnedAsync(
        Guid executionId,
        string replicaId,
        WorkflowExecutionStateStatus terminalStatus,
        string? failureReason = null,
        CancellationToken cancellationToken = default);

    Task<bool> RenewClaimAsync(Guid executionId, string replicaId, CancellationToken cancellationToken = default);

    Task<WorkflowExecutionStateRow?> GetByIdAsync(Guid executionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WorkflowExecutionStateRow>> ListAsync(
        Guid? workflowId = null,
        WorkflowExecutionStateStatus[]? statusFilter = null,
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        int page = 1,
        int pageSize = 50,
        IReadOnlyCollection<Guid>? executionIds = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Guid>> ListChildrenAsync(
        IReadOnlyCollection<Guid> parentExecutionIds,
        IReadOnlyCollection<WorkflowExecutionStateStatus> statuses,
        CancellationToken cancellationToken = default);
}
