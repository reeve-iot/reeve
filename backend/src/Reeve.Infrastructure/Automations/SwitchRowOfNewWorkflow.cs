using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;
using WorkflowEnabledState = Reeve.Domain.Entities.WorkflowEnabledState;

namespace Reeve.Infrastructure.Automations;

internal sealed class SwitchRowOfNewWorkflow(ReeveDbContext db, WorkflowDbContext workflowDb, bool enabled) : IWorkflowWriteCompanion
{
    public Guid WorkflowId { get; private set; }

    public bool TakesPartIn(WorkflowWriteIntent? intent) => intent is { WorkflowId: null };

    public Task<Func<CancellationToken, Task>> JoinAsync(CancellationToken cancellationToken)
    {
        var known = TrackedWorkflows();
        return Task.FromResult<Func<CancellationToken, Task>>(async token =>
        {
            WorkflowId = TrackedWorkflows().Except(known).Single();
            db.WorkflowEnabledStates.Add(new WorkflowEnabledState(WorkflowId, enabled));
            await db.SaveChangesAsync(token).ConfigureAwait(false);
        });
    }

    private Guid[] TrackedWorkflows() => [.. workflowDb.Workflows.Local.Select(workflow => workflow.Id)];
}
