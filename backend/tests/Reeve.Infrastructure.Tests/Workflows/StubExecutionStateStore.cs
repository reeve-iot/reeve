using Reeve.Application.Workflows;

namespace Reeve.Infrastructure.Tests.Workflows;

internal abstract class StubExecutionStateStore : IWorkflowExecutionStateStore
{
    public virtual Task<Guid> BeginAsync(
        Guid workflowId, int workflowVersion, string variablesJson, string? triggerSource, string? ownedByReplicaId,
        string? pinnedVersionsJson = null, Guid? parentExecutionId = null, CancellationToken ct = default)
        => throw new NotSupportedException();

    public virtual Task TransitionAsync(TransitionRequest request, CancellationToken ct = default)
        => throw new NotSupportedException();

    public virtual Task CompleteAsync(
        Guid executionId, WorkflowExecutionStateStatus terminalStatus, string? failureReason = null,
        int? expectedVersion = null, CancellationToken ct = default)
        => throw new NotSupportedException();

    public virtual Task<bool> CompleteIfOwnedAsync(
        Guid executionId, string replicaId, WorkflowExecutionStateStatus terminalStatus,
        string? failureReason = null, CancellationToken ct = default)
        => throw new NotSupportedException();

    public virtual Task<bool> RenewClaimAsync(Guid executionId, string replicaId, CancellationToken ct = default)
        => throw new NotSupportedException();

    public virtual Task<WorkflowExecutionStateRow?> GetByIdAsync(Guid executionId, CancellationToken ct = default)
        => throw new NotSupportedException();

    public virtual Task<IReadOnlyList<WorkflowExecutionStateRow>> ListAsync(
        Guid? workflowId = null, WorkflowExecutionStateStatus[]? statusFilter = null,
        DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null, int page = 1, int pageSize = 50,
        IReadOnlyCollection<Guid>? executionIds = null, CancellationToken ct = default)
        => throw new NotSupportedException();

    public virtual Task<IReadOnlyList<Guid>> ListChildrenAsync(
        IReadOnlyCollection<Guid> parentExecutionIds, IReadOnlyCollection<WorkflowExecutionStateStatus> statuses,
        CancellationToken ct = default)
        => throw new NotSupportedException();
}
