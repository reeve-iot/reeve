#pragma warning disable RWMACHINE001

using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Workflows.Debugging;

internal static class WorkflowDebugEndings
{
    public static WorkflowDebugEnding Of(MachineRunRow row) => row.Outcome switch
    {
        MachineRunOutcome.Completed => WorkflowDebugEnding.Completed,
        MachineRunOutcome.Cancelled => WorkflowDebugEnding.Cancelled,
        MachineRunOutcome.Failed or MachineRunOutcome.TimedOut => WorkflowDebugEnding.Failed,
        _ => throw new InvalidOperationException($"Run {row.ExecutionId} finished with the outcome {row.Outcome}, which the debugger does not know."),
    };

    public static WorkflowDebugEnding Of(WorkflowExecutionStatus status) => status switch
    {
        WorkflowExecutionStatus.Succeeded => WorkflowDebugEnding.Completed,
        WorkflowExecutionStatus.Cancelled => WorkflowDebugEnding.Cancelled,
        WorkflowExecutionStatus.Failed or WorkflowExecutionStatus.TimedOut => WorkflowDebugEnding.Failed,
        _ => throw new InvalidOperationException($"A run attempt finished as {status}, which the debugger does not know."),
    };
}
