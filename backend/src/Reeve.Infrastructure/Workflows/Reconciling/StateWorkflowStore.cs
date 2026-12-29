using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Workflows.Reconciling;

internal sealed class StateWorkflowStore(
    IConfigView<WorkflowDefinitionState> workflows,
    PublishedWorkflowVersions versions,
    WorkflowDbContext workflowDb) : IWorkflowStore
{
    public async Task<Workflow?> LoadAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        var row = workflows.Current.Find(workflowId) is { CurrentVersionId: not null } held
            ? held
            : await WorkflowDefinitionStateLoader.Rows(workflowDb.Workflows.Where(stored => stored.Id == workflowId))
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null) return null;
        var current = row.CurrentVersionId is { } versionId
            ? await LoadVersionAsync(versionId, cancellationToken).ConfigureAwait(false)
            : null;
        return WorkflowOf(row, current);
    }

    public Task<WorkflowVersion?> LoadVersionAsync(Guid versionId, CancellationToken cancellationToken) =>
        versions.FindAsync(workflowDb, versionId, cancellationToken);

    public async Task<(Guid VersionId, string DefinitionJson)?> LoadCurrentVersionOfAsync(
        Guid workflowId, CancellationToken cancellationToken) =>
        (await LoadAsync(workflowId, cancellationToken).ConfigureAwait(false))?.CurrentVersion is { } current
            ? (current.Id, current.DefinitionJson)
            : null;

    private static Workflow WorkflowOf(WorkflowRow row, WorkflowVersion? current)
    {
        var workflow = new Workflow(
            row.Id, row.Name, null, row.CreatedByUserId, default,
            executionTimeoutSeconds: row.ExecutionTimeoutSeconds, retryPolicyJson: row.RetryPolicyJson);
        workflow.ConfigureConcurrency(row.Mode, row.MaxConcurrentRuns, row.MaxQueuedRuns, row.OverflowBehavior, default);
        workflow.SetImportWarnings(row.ImportWarningsJson);
        workflow.SetCurrentVersion(current, default);
        return workflow;
    }
}
