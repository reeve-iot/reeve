#pragma warning disable RWMACHINE001
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunScripting(IWorkflowRunScopeFactory scopes, IWorkflowBlocks blocks, ILogger<WorkflowRunScripting> logger)
{
    public const string DeniedCode = WorkflowAbandonmentReasons.ScriptingDenied;

    public async Task<string?> RefusalAsync(RunImage image, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        foreach (var pin in image.PinnedVersions)
        {
            var workflow = await scope.Store.LoadAsync(pin.WorkflowId, cancellationToken).ConfigureAwait(false);
            var version = await scope.Store.LoadVersionAsync(pin.VersionId, cancellationToken).ConfigureAwait(false);
            if (workflow is null || version is null)
            {
                continue;
            }

            if (!await WorkflowScriptingGate.PermitsAsync(
                    blocks, scope.Authorization, scope.Audit, logger, workflow, version, WorkflowScriptingGate.AtResume,
                    image.ExecutionId, cancellationToken).ConfigureAwait(false))
            {
                return $"Version {pin.VersionId} of workflow {pin.WorkflowId} holds a block that needs the scripting permission, and the workflow's owner no longer has it. Give the owner the permission, then start the workflow again.";
            }
        }

        return null;
    }

    public async Task RefuseWakeAsync(RunImage image, CancellationToken cancellationToken)
    {
        if (await RefusalAsync(image, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            throw new MachineStepException(DeniedCode, refusal);
        }
    }
}
