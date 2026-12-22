using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed record WorkflowStartVersion(Workflow Workflow, WorkflowVersion Version);

internal sealed record WorkflowStartTree(
    WorkflowStartVersion Root,
    IReadOnlyList<WorkflowStartVersion> Callees,
    IReadOnlyDictionary<Guid, Guid> Pins)
{
    public static async Task<WorkflowStartTree> ReadAsync(
        IWorkflowRunScope scope, Guid workflowId, CancellationToken cancellationToken)
    {
        var workflow = await scope.Store.LoadAsync(workflowId, cancellationToken)
            ?? throw new WorkflowNotFoundException(workflowId);
        if (workflow.CurrentVersion is not { } version)
        {
            throw new WorkflowValidationException("Workflow has no published version.");
        }

        if (workflow.HasImportWarnings)
        {
            throw new WorkflowValidationException(
                "Workflow cannot be executed because it has import references this host could not resolve. "
                + "Edit the workflow to fix the references, or re-import with the correct mappings.");
        }

        var callees = new List<WorkflowStartVersion>();
        var pins = await WorkflowVersionManifestBuilder.BuildAsync(
            workflowId, version.Id, version.DefinitionJson,
            async (calleeId, ct) =>
            {
                var callee = await scope.Store.LoadAsync(calleeId, ct);
                if (callee?.CurrentVersion is not { } current
                    || !await scope.Authorization.MayReferenceWorkflowAsync(workflow.CreatedByUserId, callee, ct))
                {
                    return null;
                }

                if (callee.HasImportWarnings)
                {
                    throw new WorkflowValidationException(
                        $"Workflow '{calleeId}', which this workflow calls, cannot be executed because it has import "
                        + "references this host could not resolve. Edit that workflow to fix the references, or re-import "
                        + "it with the correct mappings.");
                }

                callees.Add(new WorkflowStartVersion(callee, current));
                return (current.Id, current.DefinitionJson);
            },
            cancellationToken);

        return new WorkflowStartTree(new WorkflowStartVersion(workflow, version), callees, pins);
    }
}
