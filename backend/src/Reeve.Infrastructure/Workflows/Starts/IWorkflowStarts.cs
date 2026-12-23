#pragma warning disable RWMACHINE001

using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed record WorkflowStartedProgram(WorkflowStartResult Result, MachineProgram? Program);

internal interface IWorkflowStarts
{
    Task<WorkflowStartResult> StartAsync(WorkflowStartCommand command, CancellationToken cancellationToken);

    Task<WorkflowStartedProgram> StartWithProgramAsync(WorkflowStartCommand command, CancellationToken cancellationToken);
}
