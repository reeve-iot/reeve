using Reeve.Infrastructure.Automations;

namespace Reeve.Infrastructure.Workflows.Reconciling;

internal sealed class WorkflowDeletionConvergence(
    IWorkflowCoordinators coordinators,
    IWorkflowDeleteAudit audit)
{
    public async Task RunAsync(IReadOnlyCollection<Guid> gone)
    {
        var cancelled = gone.Select(id => (Id: id, Runs: coordinators.Forget(id)))
            .Where(entry => entry.Runs.Count > 0).ToList();
        foreach (var (id, runs) in cancelled)
            await audit.WriteCancelledRunsAsync(id, await audit.FindDeleterAsync(id, CancellationToken.None), runs);
    }
}
