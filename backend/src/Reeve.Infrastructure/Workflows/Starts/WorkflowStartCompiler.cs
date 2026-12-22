#pragma warning disable RWMACHINE001

using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine;
using Reeve.Infrastructure.Workflows.Grains;

namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed record WorkflowStartProgram(WorkflowStartVersion Source, MachineCallee Callee);

internal sealed record WorkflowStartCompilation(IReadOnlyList<WorkflowStartProgram> Programs, MachineLinkRoot Root);

internal sealed class WorkflowStartCompiler(WorkflowPrograms programs, WorkflowStartRefusalRecorder recorder)
{
    public async Task<WorkflowStartCompilation> CompileAsync(
        IWorkflowRunScope scope, WorkflowStartCommand command, WorkflowStartTree tree, CancellationToken cancellationToken)
    {
        var compiled = new List<WorkflowStartProgram>();
        foreach (var member in tree.Callees.Prepend(tree.Root))
        {
            compiled.Add(await CompileAsync(scope, command, tree, member, cancellationToken));
        }

        var callees = new CompiledCallees(compiled.Skip(1).ToDictionary(
            program => (program.Source.Workflow.Id, program.Source.Version.Id), program => program.Callee));
        return new WorkflowStartCompilation(
            compiled, WorkflowPrograms.RootOf(command.WorkflowId, compiled[0].Callee, tree.Pins, callees));
    }

    private async Task<WorkflowStartProgram> CompileAsync(
        IWorkflowRunScope scope, WorkflowStartCommand command, WorkflowStartTree tree, WorkflowStartVersion member,
        CancellationToken cancellationToken)
    {
        var (workflow, version) = member;
        CompiledWorkflowVersion compiled;
        try
        {
            compiled = await programs.CompileAsync(version, tree.Pins, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception fault)
        {
            throw await recorder.UnansweredAsync(scope, command, tree.Root.Version.Id, workflow.Id, version.Id, fault);
        }

        return compiled.Program is null
            ? throw await recorder.DoesNotCompileAsync(
                scope, command, tree.Root.Version.Id, workflow.Id, version.Id, compiled.Verdict.Diagnostics)
            : new WorkflowStartProgram(member, WorkflowPrograms.CalleeOf(workflow, compiled));
    }

    private sealed class CompiledCallees(IReadOnlyDictionary<(Guid, Guid), MachineCallee> callees) : IMachineCalleeSource
    {
        public ValueTask<MachineCallee?> LoadAsync(Guid workflowId, Guid versionId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(callees.GetValueOrDefault((workflowId, versionId)));
    }
}
