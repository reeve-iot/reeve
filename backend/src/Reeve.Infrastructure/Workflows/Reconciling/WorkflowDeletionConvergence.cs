using Reeve.Infrastructure.Automations;

namespace Reeve.Infrastructure.Workflows.Reconciling;

internal sealed class WorkflowDeletionConvergence(
    IWorkflowCoordinators coordinators,
    IWorkflowDeleteAudit audit,
    AutomationTriggerReloader reloader)
{
    public async Task RunAsync(IReadOnlyCollection<Guid> gone)
    {
        reloader.RequestSyncHere();
        var cancelled = gone.Select(id => (Id: id, Runs: coordinators.Forget(id)))
            .Where(entry => entry.Runs.Count > 0).ToList();
        foreach (var (id, runs) in cancelled)
            await audit.WriteCancelledRunsAsync(id, await audit.FindDeleterAsync(id, CancellationToken.None), runs);
    }
}
