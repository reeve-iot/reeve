using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations;

internal sealed class WorkflowRowAnnouncement(
    ReeveDbContext db,
    WorkflowDbContext workflowDb,
    IBusinessEvents events,
    Func<Guid> workflowId) : IWorkflowWriteCompanion
{
    private sealed record Row(string Name, int? ExecutionTimeoutSeconds, string? RetryPolicyJson);

    public bool TakesPartIn(WorkflowWriteIntent? intent) => intent is not null;

    public async Task<Func<CancellationToken, Task>> JoinAsync(CancellationToken cancellationToken)
    {
        var id = workflowId();
        var before = await ReadAsync(id, cancellationToken).ConfigureAwait(false);
        return token => AnnounceAsync(id, before, token);
    }

    private Task<Row?> ReadAsync(Guid id, CancellationToken cancellationToken) =>
        workflowDb.Workflows.AsNoTracking().Where(workflow => workflow.Id == id)
            .Select(workflow => new Row(workflow.Name, workflow.ExecutionTimeoutSeconds, workflow.RetryPolicyJson))
            .SingleOrDefaultAsync(cancellationToken);

    private async Task AnnounceAsync(Guid id, Row? before, CancellationToken cancellationToken)
    {
        var after = await ReadAsync(id, cancellationToken).ConfigureAwait(false);
        if (before is null || after is null || before == after) return;

        if (before.Name != after.Name)
            events.Raise(db, new ObjectRenamed(HomeObjectKind.Workflow, id));
        if (before.ExecutionTimeoutSeconds != after.ExecutionTimeoutSeconds || before.RetryPolicyJson != after.RetryPolicyJson)
            events.Raise(db, new WorkflowFactsChanged([id]));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
