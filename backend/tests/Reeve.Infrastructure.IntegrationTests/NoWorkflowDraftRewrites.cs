using Reeve.Application.Devices.ModelChanges;

namespace Reeve.Infrastructure.IntegrationTests;

internal sealed class NoWorkflowDraftRewrites : IWorkflowDraftRewriter
{
    public Task<IReadOnlyList<Guid>> CandidatesAsync(IReadOnlyCollection<Guid> oldDeviceIds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Guid>>([]);

    public Task<WorkflowDraftRewriteResult> RewriteAsync(IDeviceReferenceMap map, IReadOnlyCollection<Guid> oldDeviceIds,
        IReadOnlyCollection<Guid> lockedWorkflowIds, CancellationToken cancellationToken) =>
        Task.FromResult(WorkflowDraftRewriteResult.None);
}
