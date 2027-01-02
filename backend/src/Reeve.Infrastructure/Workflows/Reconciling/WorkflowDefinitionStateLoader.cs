using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Workflows.Reconciling;

internal sealed record WorkflowDefinitionRows(List<WorkflowRow> Workflows, List<WorkflowEnabledRow> Enabled);

internal static class WorkflowDefinitionStateLoader
{
    internal static ConfigParts<ConfigurationRead, WorkflowDefinitionRows> Parts { get; } = new(
        new WorkflowDefinitionRows([], []),
        new(
            [typeof(Workflow)],
            async (read, rows, ct) => rows with { Workflows = await ReadWorkflowsAsync(read.Workflows, ct).ConfigureAwait(false) }),
        new(
            [typeof(WorkflowEnabledState)],
            async (read, rows, ct) => rows with { Enabled = await ReadEnabledAsync(read.Db, ct).ConfigureAwait(false) }));

    internal static async Task<WorkflowDefinitionRows> LoadAsync(
        WorkflowDbContext workflowDb, ReeveDbContext db, CancellationToken cancellationToken) =>
        new(
            await ReadWorkflowsAsync(workflowDb, cancellationToken).ConfigureAwait(false),
            await ReadEnabledAsync(db, cancellationToken).ConfigureAwait(false));

    private static Task<List<WorkflowRow>> ReadWorkflowsAsync(WorkflowDbContext workflowDb, CancellationToken cancellationToken) =>
        Rows(workflowDb.Workflows.OrderBy(row => row.Id)).ToListAsync(cancellationToken);

    private static Task<List<WorkflowEnabledRow>> ReadEnabledAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.WorkflowEnabledStates.AsNoTracking().OrderBy(row => row.WorkflowId)
            .Select(row => new WorkflowEnabledRow(row.WorkflowId, row.IsEnabled))
            .ToListAsync(cancellationToken);

    internal static IQueryable<WorkflowRow> Rows(IQueryable<Workflow> workflows) => workflows.AsNoTracking()
        .Select(row => new WorkflowRow(
            row.Id, row.Name, row.CreatedByUserId, row.CurrentVersionId, row.ImportWarningsJson,
            row.ExecutionTimeoutSeconds, row.RetryPolicyJson, row.Mode, row.MaxConcurrentRuns, row.MaxQueuedRuns,
            row.OverflowBehavior));
}
