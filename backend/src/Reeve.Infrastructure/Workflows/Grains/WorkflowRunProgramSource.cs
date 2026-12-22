#pragma warning disable RWMACHINE001
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunProgramSource(
    WorkflowLinkRoots roots,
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
        var root = await roots.BuildAsync(image.WorkflowId, pins, Refusal, cancellationToken).ConfigureAwait(false)
            ?? throw new RunImageException(
                RunImageRules.ProgramMismatch,
                $"Version {versionId} of workflow {image.WorkflowId}, which run {image.ExecutionId} started on, is no longer stored. Start the workflow again.");
        ForgetRefusal(versionId);
        return root with { Callees = new ForgettingCallees(this, root.Callees) };
    }

    private Exception Refusal(WorkflowVersionRefusal refusal)
    {
        var (workflowId, versionId, verdict) = refusal;
        var diagnostics = verdict.Diagnostics;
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

    private sealed class ForgettingCallees(WorkflowRunProgramSource source, IMachineCalleeSource inner) : IMachineCalleeSource
    {
        public async ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken)
        {
            var callee = await inner.LoadAsync(workflowId, versionId, cancellationToken).ConfigureAwait(false);
            if (callee is not null)
            {
                source.ForgetRefusal(versionId);
            }

            return callee;
        }
    }
}
