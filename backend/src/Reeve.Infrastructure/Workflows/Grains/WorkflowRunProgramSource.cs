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
    WorkflowPrograms programs,
    WorkflowRunScripting scripting,
    IWorkflowBlocks blocks,
    TimeProvider clock,
    TimeSpan giveUp) : IMachineProgramSource
{
    private readonly Lock gate = new();
    private readonly ExpiringEntries<Guid, FirstRefusal> firstRefusals = new(clock);

    public async Task<MachineLinkRoot> RootForResumeAsync(RunImage image, CancellationToken cancellationToken)
    {
        var pins = image.PinnedVersions.ToDictionary(pin => pin.WorkflowId, pin => pin.VersionId);
        var versionId = pins[image.WorkflowId];
        var root = await LoadAsync(image.WorkflowId, versionId, pins, image.ExecutionId, cancellationToken).ConfigureAwait(false)
            ?? throw new RunImageException(
                RunImageRules.ProgramMismatch,
                $"Version {versionId} of workflow {image.WorkflowId}, which run {image.ExecutionId} started on, is no longer stored. Start the workflow again.");
        return WorkflowPrograms.RootOf(image.WorkflowId, root, pins, new PinnedCallees(this, pins, image.ExecutionId));
    }

    private async Task<MachineCallee?> LoadAsync(
        Guid workflowId, Guid versionId, IReadOnlyDictionary<Guid, Guid> pins, Guid executionId, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var workflow = await scope.Store.LoadAsync(workflowId, cancellationToken).ConfigureAwait(false);
        var version = await scope.Store.LoadVersionAsync(versionId, cancellationToken).ConfigureAwait(false);
        if (workflow is null || version is null || version.WorkflowId != workflowId)
        {
            return null;
        }

        var compiled = await programs.CompileAsync(version, pins, cancellationToken).ConfigureAwait(false);
        if (compiled.Program is null)
        {
            throw Refusal(workflowId, versionId, compiled.Verdict.Diagnostics);
        }

        if (await scripting.RefusalAsync(scope, new WorkflowRunPinnedVersion(workflow, version), executionId, cancellationToken)
                .ConfigureAwait(false) is { } denial)
        {
            throw new MachineLinkException(WorkflowRunScripting.DeniedCode, denial);
        }

        return WorkflowPrograms.CalleeOf(workflow, compiled);
    }

    private Exception Refusal(Guid workflowId, Guid versionId, IReadOnlyList<CompilationDiagnostic> diagnostics)
    {
        if (diagnostics.FirstOrDefault(diagnostic => diagnostic.RuleId == CompilationRules.BlockTypeUnknown) is not { } unknown)
        {
            return new RunImageException(
                RunImageRules.ProgramMismatch,
                $"Version {versionId} of workflow {workflowId} compiled when the run started and no longer does ({diagnostics[0].RuleId}: {diagnostics[0].Message}). Fix the workflow or restore what it uses, then start it again.");
        }

        return RefusedFor(versionId) < giveUp
            ? new WorkflowBlocksNotRegisteredYetException(workflowId, versionId, unknown.Message)
            : new MachineLinkException(
                MachineRules.BlockNotRegistered,
                $"Version {versionId} of workflow {workflowId} holds a block that has not been registered on this replica for {giveUp}: {unknown.Message} Install the plugin that brings the block, then start the workflow again.");
    }

    private TimeSpan RefusedFor(Guid versionId)
    {
        lock (gate)
        {
            var generation = blocks.Generation;
            var first = firstRefusals.TryGet(versionId, out var known) && known.Generation == generation
                ? known
                : new FirstRefusal(generation, clock.GetTimestamp());
            firstRefusals.Set(versionId, first, giveUp * 2);
            return clock.GetElapsedTime(first.At);
        }
    }

    private readonly record struct FirstRefusal(string Generation, long At);

    private sealed class PinnedCallees(WorkflowRunProgramSource source, IReadOnlyDictionary<Guid, Guid> pins, Guid executionId)
        : IMachineCalleeSource
    {
        public async ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken) =>
            await source.LoadAsync(workflowId, versionId, pins, executionId, cancellationToken).ConfigureAwait(false);
    }
}
