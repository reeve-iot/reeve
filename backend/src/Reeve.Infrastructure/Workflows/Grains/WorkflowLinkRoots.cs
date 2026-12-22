#pragma warning disable RWMACHINE001
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed record WorkflowVersionRefusal(Guid WorkflowId, Guid VersionId, CompilationVerdict Verdict);

internal sealed class WorkflowLinkRoots(IWorkflowRunScopeFactory scopes, WorkflowCompilationService compiler)
{
    public async Task<MachineLinkRoot?> BuildAsync(
        Guid workflowId,
        IReadOnlyDictionary<Guid, Guid> pins,
        Func<WorkflowVersionRefusal, Exception> refuse,
        CancellationToken cancellationToken)
    {
        if (await LoadAsync(workflowId, pins[workflowId], pins, refuse, cancellationToken).ConfigureAwait(false) is not { } root)
        {
            return null;
        }

        return new MachineLinkRoot(
            root.Program, root.Verdict, workflowId, root.OwnerId, root.RunPolicy, pins, new PinnedCallees(this, pins, refuse));
    }

    private async Task<MachineCallee?> LoadAsync(
        Guid workflowId,
        Guid versionId,
        IReadOnlyDictionary<Guid, Guid> pins,
        Func<WorkflowVersionRefusal, Exception> refuse,
        CancellationToken cancellationToken)
    {
        var (workflow, version) = await ReadAsync(workflowId, versionId, cancellationToken).ConfigureAwait(false);
        if (workflow is null || version is null || version.WorkflowId != workflowId)
        {
            return null;
        }

        var compiled = await compiler.EnsureProgramAsync(version, pins, cancellationToken).ConfigureAwait(false);
        if (compiled.Program is not { } program)
        {
            throw refuse(new WorkflowVersionRefusal(workflowId, versionId, compiled.Verdict));
        }

        return new MachineCallee(
            program, compiled.Verdict, workflow.CreatedByUserId,
            new MachineCalleeRunPolicy(workflow.ExecutionTimeoutSeconds, workflow.RetryPolicyJson));
    }

    private async Task<(Workflow? Workflow, WorkflowVersion? Version)> ReadAsync(
        Guid workflowId, Guid versionId, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var workflow = await scope.Store.LoadAsync(workflowId, cancellationToken).ConfigureAwait(false);
        var version = await scope.Store.LoadVersionAsync(versionId, cancellationToken).ConfigureAwait(false);
        return (workflow, version);
    }

    private sealed class PinnedCallees(
        WorkflowLinkRoots roots, IReadOnlyDictionary<Guid, Guid> pins, Func<WorkflowVersionRefusal, Exception> refuse)
        : IMachineCalleeSource
    {
        public async ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken) =>
            await roots.LoadAsync(workflowId, versionId, pins, refuse, cancellationToken).ConfigureAwait(false);
    }
}
