using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Automations.Seams;

internal sealed class BootHeldRecoveryStore(IWorkflowRunRecoveryStore inner, IWorkflowBootHold bootHold) : IWorkflowRunRecoveryStore
{
    public Task<IReadOnlyList<WorkflowRunStateRow>> ClaimAbandonedRunsAsync(
        WorkflowRunRecoveryClaim request, CancellationToken cancellationToken) =>
        bootHold.IsHolding
            ? Task.FromResult<IReadOnlyList<WorkflowRunStateRow>>([])
            : inner.ClaimAbandonedRunsAsync(request, cancellationToken);

    public Task<bool> RenewClaimAsync(Guid executionId, string? claimedByReplicaId, CancellationToken cancellationToken) =>
        inner.RenewClaimAsync(executionId, claimedByReplicaId, cancellationToken);
}
