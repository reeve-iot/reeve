using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using Editor = ReeveWorkflow.Editor;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class WorkflowDraftRewriter(ReeveDbContext hostDb, WorkflowDbContext workflowDb, Editor.IWorkflowEditor editor)
    : IWorkflowDraftRewriter
{
    public async Task<IReadOnlyList<Guid>> CandidatesAsync(IReadOnlyCollection<Guid> oldDeviceIds, CancellationToken cancellationToken) =>
        oldDeviceIds.Count == 0 ? [] : (await DraftsMentioningAsync(oldDeviceIds, cancellationToken).ConfigureAwait(false)).Order().ToList();

    public async Task<WorkflowDraftRewriteResult> RewriteAsync(IDeviceReferenceMap map, IReadOnlyCollection<Guid> oldDeviceIds,
        IReadOnlyCollection<Guid> lockedWorkflowIds, CancellationToken cancellationToken)
    {
        if (hostDb.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Workflow drafts are rewritten inside the caller's transaction.");
        var candidates = await CandidatesAsync(oldDeviceIds, cancellationToken).ConfigureAwait(false);
        if (candidates.Count == 0) return WorkflowDraftRewriteResult.None;
        var skipped = candidates.Where(id => !lockedWorkflowIds.Contains(id))
            .Select(id => $"workflow {id}: the draft gained a reference while the rewrite was locking and was not rewritten").ToList();
        var locked = candidates.Where(lockedWorkflowIds.Contains).ToList();
        foreach (var id in locked) await LockAsync(id, cancellationToken).ConfigureAwait(false);

        var workflows = await workflowDb.Workflows.AsNoTracking().Include(workflow => workflow.DraftVersion)
            .Where(workflow => locked.Contains(workflow.Id) && workflow.DraftVersionId != null)
            .OrderBy(workflow => workflow.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var rewritten = new List<Guid>();
        var changes = new List<WorkflowDraftKeyChange>();
        foreach (var workflow in workflows)
        {
            var draft = workflow.DraftVersion!;
            string? definition;
            var keyChanges = new List<(string OldReference, string NewReference)>();
            try { definition = WorkflowDraftDefinitionRewrite.Rewrite(draft.DefinitionJson, map, keyChanges); }
            catch (Exception unreadable) when (unreadable is not OperationCanceledException)
            {
                skipped.Add($"workflow {workflow.Id}: the draft does not read and was not rewritten, {unreadable.Message}");
                continue;
            }
            if (definition is null) continue;
            var transaction = hostDb.Database.CurrentTransaction!;
            var savepoint = $"draft_rewrite_{rewritten.Count + skipped.Count}";
            await transaction.CreateSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
            try
            {
                using var unchangedFolder = Automations.AutomationFolderLock.ExemptWorkflowWrite();
                await editor.UpdateAsync(workflow.CreatedByUserId, workflow.Id, new Editor.UpdateWorkflowRequest(
                    workflow.Name, workflow.Description, definition, draft.InputParametersJson, draft.OutputParametersJson,
                    workflow.HostMetadata, workflow.ExecutionTimeoutSeconds, workflow.RetryPolicyJson, null, false, null, null, null, null,
                    workflow.CheckpointPolicyJson), cancellationToken).ConfigureAwait(false);
                await transaction.ReleaseSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
                rewritten.Add(workflow.Id);
                changes.AddRange(keyChanges.Select(change => new WorkflowDraftKeyChange(workflow.Id, change.OldReference, change.NewReference)));
            }
            catch (Exception refused) when (refused is InvalidWorkflowDefinitionException or Editor.InvalidWorkflowEditRequestException)
            {
                await transaction.RollbackToSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
                await transaction.ReleaseSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
                workflowDb.ChangeTracker.Clear();
                skipped.Add($"workflow {workflow.Id}: the draft was not rewritten, {refused.Message}");
            }
        }
        return new WorkflowDraftRewriteResult(rewritten, skipped, changes);
    }

    private async Task<List<Guid>> DraftsMentioningAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        var patterns = deviceIds.Select(id => $"%{id:D}%").ToArray();
        return await (from workflow in workflowDb.Workflows
                join version in workflowDb.WorkflowVersions on workflow.DraftVersionId equals version.Id
                where patterns.Any(pattern => EF.Functions.ILike(PostgresJsonFunctions.ToText(version.DefinitionJson), pattern))
                select workflow.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task LockAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        var workflows = Entity<Workflow>();
        var table = StoreObjectIdentifier.Table(workflows.GetTableName()!, workflows.GetSchema());
        var id = $"\"{workflows.FindProperty(nameof(Workflow.Id))!.GetColumnName(table)}\"";
        var sql = $"SELECT 1 FROM {Table(workflows)} WHERE {id} = {{0}} FOR UPDATE";
        await hostDb.Database.ExecuteSqlRawAsync(sql, new object[] { workflowId }, cancellationToken)
            .ConfigureAwait(false);
    }

    private IEntityType Entity<T>() => workflowDb.Model.FindEntityType(typeof(T))!;

    private static string Table(IEntityType type) =>
        type.GetSchema() is { } schema ? $"\"{schema}\".\"{type.GetTableName()}\"" : $"\"{type.GetTableName()}\"";
}
