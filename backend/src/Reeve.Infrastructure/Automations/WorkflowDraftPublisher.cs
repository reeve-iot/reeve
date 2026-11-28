using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;
using Editor = ReeveWorkflow.Editor;

namespace Reeve.Infrastructure.Automations;

public sealed class WorkflowDraftPublisher(
    WorkflowDbContext workflowDb,
    ReeveDbContext db,
    Editor.IWorkflowEditor editor,
    IDeviceModelRevalidator modelRevalidator,
    ILogger<WorkflowDraftPublisher> logger)
{
    public async Task<IReadOnlyList<ImportedWorkflowPublication>> PublishAsync(Guid userId, IReadOnlyList<Guid> workflowIds)
    {
        if (workflowIds.Count == 0)
            return [];

        var drafts = await workflowDb.Workflows
            .AsNoTracking()
            .Where(w => workflowIds.Contains(w.Id))
            .Where(w => w.DraftVersion != null)
            .Select(w => new Draft(w.Id, w.DraftVersion!.Id, w.DraftVersion.VersionNumber, w.DraftVersion.DefinitionJson))
            .ToDictionaryAsync(w => w.WorkflowId, CancellationToken.None)
            .ConfigureAwait(false);

        var outcomes = new Dictionary<Guid, ImportedWorkflowPublication>();
        foreach (var workflowId in CalleesFirst(workflowIds, drafts.ToDictionary(d => d.Key, d => (string?)d.Value.DefinitionJson)))
        {
            outcomes[workflowId] = drafts.GetValueOrDefault(workflowId) is { } draft
                ? await PublishOneAsync(userId, draft).ConfigureAwait(false)
                : new ImportedWorkflowPublication(workflowId, WorkflowSaveOutcome.Unchanged, null, null, []);
        }

        return [.. workflowIds.Select(id => outcomes[id])];
    }

    internal static IReadOnlyList<Guid> CalleesFirst(
        IReadOnlyList<Guid> workflowIds, IReadOnlyDictionary<Guid, string?> definitions)
    {
        var inSet = workflowIds.ToHashSet();
        var visited = new HashSet<Guid>();
        var order = new List<Guid>(workflowIds.Count);

        void Visit(Guid id)
        {
            if (!visited.Add(id))
                return;
            foreach (var callee in SubWorkflowReferences.Read(definitions.GetValueOrDefault(id)).Where(inSet.Contains).Order())
                Visit(callee);
            order.Add(id);
        }

        foreach (var id in workflowIds)
            Visit(id);
        return order;
    }

    private sealed record Draft(Guid WorkflowId, Guid VersionId, int VersionNumber, string DefinitionJson);

    private async Task<ImportedWorkflowPublication> PublishOneAsync(Guid userId, Draft draft)
    {
        ImportedWorkflowPublication Stays(WorkflowSaveOutcome outcome, IReadOnlyList<CompilationDiagnosticResponse> diagnostics) =>
            new(draft.WorkflowId, outcome, draft.VersionId, draft.VersionNumber, diagnostics);

        try
        {
            var published = await editor.PublishAsync(userId, draft.WorkflowId, CancellationToken.None).ConfigureAwait(false);
            try
            {
                await WorkflowPublishModelRescanner.RescanAsync(
                    db, modelRevalidator, draft.WorkflowId, [], CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception scanFault)
            {
                logger.LogWarning(scanFault,
                    "Workflow {WorkflowId} published, but device-reference scan failed and should be retried.",
                    draft.WorkflowId);
            }
            return new ImportedWorkflowPublication(
                draft.WorkflowId, WorkflowSaveOutcome.Published, published.VersionId, published.VersionNumber, []);
        }
        catch (WorkflowDoesNotCompileException refused)
        {
            return Stays(WorkflowSaveOutcome.DraftDoesNotCompile, CompilationDiagnosticResponses.From(refused.Diagnostics));
        }
        catch (InvalidWorkflowDefinitionException unreadable)
        {
            return Stays(WorkflowSaveOutcome.DraftDoesNotCompile,
                [new CompilationDiagnosticResponse(CompilationRules.DefinitionUnreadable, unreadable.Message, null, null, [], null)]);
        }
        catch (Editor.WorkflowPublishInHostTransactionException)
        {
            throw;
        }
        catch (Exception unanswered)
        {
            logger.LogWarning(unanswered,
                "Workflow {WorkflowId} was imported as a draft and its publish could not be finished; publish it again later.",
                draft.WorkflowId);
            return Stays(WorkflowSaveOutcome.PublishDeferred, []);
        }
    }
}
