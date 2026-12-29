using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Workflows.Reconciling;

internal static class WorkflowDefinitionStateLoader
{
    internal static async Task<(List<WorkflowRow> Workflows, List<WorkflowEnabledRow> Enabled)> LoadAsync(
        WorkflowDbContext workflowDb, ReeveDbContext db, CancellationToken cancellationToken)
    {
        var workflows = await Rows(workflowDb.Workflows.OrderBy(row => row.Id)).ToListAsync(cancellationToken);
        var enabled = await db.WorkflowEnabledStates.AsNoTracking().OrderBy(row => row.WorkflowId)
            .Select(row => new WorkflowEnabledRow(row.WorkflowId, row.IsEnabled))
            .ToListAsync(cancellationToken);
        return (workflows, enabled);
    }

    internal static IQueryable<WorkflowRow> Rows(IQueryable<Workflow> workflows) => workflows.AsNoTracking()
        .Select(row => new WorkflowRow(
            row.Id, row.Name, row.CreatedByUserId, row.CurrentVersionId, row.ImportWarningsJson,
            row.ExecutionTimeoutSeconds, row.RetryPolicyJson, row.Mode, row.MaxConcurrentRuns, row.MaxQueuedRuns,
            row.OverflowBehavior));
}
