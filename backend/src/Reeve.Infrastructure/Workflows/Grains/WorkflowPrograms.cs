#pragma warning disable RWMACHINE001
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowPrograms(WorkflowCompilationService compiler)
{
    public Task<CompiledWorkflowVersion> CompileAsync(
        WorkflowVersion version, IReadOnlyDictionary<Guid, Guid> pins, CancellationToken cancellationToken) =>
        compiler.EnsureProgramAsync(version, pins, cancellationToken);

    public static MachineCallee CalleeOf(Workflow workflow, CompiledWorkflowVersion compiled) =>
        compiled.Program is { } program
            ? new MachineCallee(
                program, compiled.Verdict, workflow.CreatedByUserId,
                new MachineCalleeRunPolicy(workflow.ExecutionTimeoutSeconds, workflow.RetryPolicyJson))
            : throw new InvalidOperationException(
                $"Version {compiled.Verdict.WorkflowVersionId} of workflow {workflow.Id} has no program: refuse a version that does not compile before making a callee of it.");

    public static MachineLinkRoot RootOf(
        Guid workflowId, MachineCallee root, IReadOnlyDictionary<Guid, Guid> pins, IMachineCalleeSource callees) =>
        new(root.Program, root.Verdict, workflowId, root.OwnerId, root.RunPolicy, pins, callees);
}
