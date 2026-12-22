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

    public async Task<IReadOnlyList<WorkflowRunPinnedVersion>> PinnedAsync(RunImage image, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var pinned = new List<WorkflowRunPinnedVersion>();
        foreach (var pin in image.PinnedVersions)
        {
            var workflow = await scope.Store.LoadAsync(pin.WorkflowId, cancellationToken).ConfigureAwait(false);
            var version = await scope.Store.LoadVersionAsync(pin.VersionId, cancellationToken).ConfigureAwait(false);
            if (workflow is not null && version is not null)
            {
                pinned.Add(new WorkflowRunPinnedVersion(workflow, version));
            }
        }

        return pinned;
    }

    public async Task<string?> RefusalAsync(
        IWorkflowRunScope scope, WorkflowRunPinnedVersion pinned, Guid executionId, CancellationToken cancellationToken) =>
        await WorkflowScriptingGate.PermitsAsync(
                blocks, scope.Authorization, scope.Audit, logger, pinned.Workflow, pinned.Version, WorkflowScriptingGate.AtResume,
                executionId, cancellationToken).ConfigureAwait(false)
            ? null
            : $"Version {pinned.Version.Id} of workflow {pinned.Workflow.Id} holds a block that needs the scripting permission, and the workflow's owner no longer has it. Give the owner the permission, then start the workflow again.";

    public async Task RefuseWakeAsync(
        IReadOnlyList<WorkflowRunPinnedVersion> pinned, Guid executionId, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        foreach (var version in pinned)
        {
            if (await RefusalAsync(scope, version, executionId, cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                throw new MachineStepException(DeniedCode, refusal);
            }
        }
    }
}

internal sealed record WorkflowRunPinnedVersion(Workflow Workflow, WorkflowVersion Version);
