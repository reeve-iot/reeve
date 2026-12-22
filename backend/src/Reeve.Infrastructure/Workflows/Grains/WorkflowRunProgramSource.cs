#pragma warning disable RWMACHINE001
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunProgramSource(
    IWorkflowRunScopeFactory scopes,
    WorkflowCompilationService compiler,
    WorkflowRunScripting scripting,
    TimeProvider clock,
    TimeSpan giveUp) : IMachineProgramSource
{
    private readonly Lock gate = new();
    private readonly ExpiringEntries<Guid, DateTimeOffset> firstRefusals = new(clock);

    public async Task<MachineLinkRoot> RootForResumeAsync(RunImage image, CancellationToken cancellationToken)
    {
        if (await scripting.RefusalAsync(image, cancellationToken).ConfigureAwait(false) is { } denial)
        {
            throw new MachineLinkException(WorkflowRunScripting.DeniedCode, denial);
        }

        var pins = image.PinnedVersions.ToDictionary(pin => pin.WorkflowId, pin => pin.VersionId);
        var versionId = pins[image.WorkflowId];
        var root = await LoadAsync(image.WorkflowId, versionId, pins, cancellationToken).ConfigureAwait(false)
            ?? throw new RunImageException(
                RunImageRules.ProgramMismatch,
                $"Version {versionId} of workflow {image.WorkflowId}, which run {image.ExecutionId} started on, is no longer stored. Start the workflow again.");
        return new MachineLinkRoot(
            root.Program, root.Verdict, image.WorkflowId, root.OwnerId, root.RunPolicy, pins, new PinnedCallees(this, pins));
    }

    private async Task<MachineCallee?> LoadAsync(
        Guid workflowId, Guid versionId, IReadOnlyDictionary<Guid, Guid> pins, CancellationToken cancellationToken)
    {
        var (workflow, version) = await ReadAsync(workflowId, versionId, cancellationToken).ConfigureAwait(false);
        if (workflow is null || version is null || version.WorkflowId != workflowId)
        {
            return null;
        }

        var compiled = await compiler.EnsureProgramAsync(version, pins, cancellationToken).ConfigureAwait(false);
        if (compiled.Program is not { } program)
        {
            throw Refusal(workflowId, versionId, compiled.Verdict.Diagnostics);
        }

        ForgetRefusal(versionId);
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

    private Exception Refusal(Guid workflowId, Guid versionId, IReadOnlyList<CompilationDiagnostic> diagnostics)
    {
        if (diagnostics.FirstOrDefault(diagnostic => diagnostic.RuleId == CompilationRules.BlockTypeUnknown) is not { } unknown)
        {
            return new RunImageException(
                RunImageRules.ProgramMismatch,
                $"Version {versionId} of workflow {workflowId} compiled when the run started and no longer does ({diagnostics[0].RuleId}: {diagnostics[0].Message}). Fix the workflow or restore what it uses, then start it again.");
        }

        return clock.GetUtcNow() - FirstRefusedAt(versionId) < giveUp
            ? new WorkflowBlocksNotRegisteredYetException(workflowId, versionId, unknown.Message)
            : new MachineLinkException(
                MachineRules.BlockNotRegistered,
                $"Version {versionId} of workflow {workflowId} holds a block that has not been registered on this replica for {giveUp}: {unknown.Message} Install the plugin that brings the block, then start the workflow again.");
    }

    private DateTimeOffset FirstRefusedAt(Guid versionId)
    {
        lock (gate)
        {
            var first = firstRefusals.TryGet(versionId, out var known) ? known : clock.GetUtcNow();
            firstRefusals.Set(versionId, first, giveUp * 2);
            return first;
        }
    }

    private void ForgetRefusal(Guid versionId)
    {
        lock (gate)
        {
            firstRefusals.Remove(versionId);
        }
    }

    private sealed class PinnedCallees(WorkflowRunProgramSource source, IReadOnlyDictionary<Guid, Guid> pins) : IMachineCalleeSource
    {
        public async ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken) =>
            await source.LoadAsync(workflowId, versionId, pins, cancellationToken).ConfigureAwait(false);
    }
}
