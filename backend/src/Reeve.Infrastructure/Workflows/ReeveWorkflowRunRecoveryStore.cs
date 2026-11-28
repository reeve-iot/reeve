using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Workflows;

public sealed class ReeveWorkflowRunRecoveryStore(IServiceScopeFactory scopeFactory) : IWorkflowRunRecoveryStore
{
    private readonly EfWorkflowRunRecoveryStore inner = new(scopeFactory);

    public Task<IReadOnlyList<WorkflowRunStateRow>> ClaimAbandonedRunsAsync(
        WorkflowRunRecoveryClaim request, CancellationToken cancellationToken) =>
        inner.ClaimAbandonedRunsAsync(request, cancellationToken);

    public Task<bool> RenewClaimAsync(
        Guid executionId, string? claimedByReplicaId, CancellationToken cancellationToken) =>
        inner.RenewClaimAsync(executionId, claimedByReplicaId, cancellationToken);
}
