#pragma warning disable RWMACHINE001
using Reeve.Application.Workflows;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows;

internal static class MachineRunViews
{
    public static WorkflowExecutionStateStatus StatusOf(MachineRunRow row) => row.State switch
    {
        MachineRunState.Admitted or MachineRunState.Queued or MachineRunState.RestartPending => WorkflowExecutionStateStatus.Pending,
        MachineRunState.Running => WorkflowExecutionStateStatus.Running,
        MachineRunState.Parked => row.ParkedKind switch
        {
            MachineRunParkedKind.Sleep => WorkflowExecutionStateStatus.Sleeping,
            MachineRunParkedKind.Trigger or MachineRunParkedKind.Recheck => WorkflowExecutionStateStatus.Suspended,
            _ => throw new InvalidOperationException($"Run {row.ExecutionId} is parked as {row.ParkedKind}, which has no execution status."),
        },
        MachineRunState.Finished => row.Outcome switch
        {
            MachineRunOutcome.Completed => WorkflowExecutionStateStatus.Completed,
            MachineRunOutcome.Failed or MachineRunOutcome.TimedOut => WorkflowExecutionStateStatus.Failed,
            MachineRunOutcome.Cancelled => WorkflowExecutionStateStatus.Cancelled,
            _ => throw new InvalidOperationException($"Run {row.ExecutionId} finished with the outcome {row.Outcome}, which has no execution status."),
        },
        _ => throw new InvalidOperationException($"Run {row.ExecutionId} is in the state {row.State}, which has no execution status."),
    };

    public static WorkflowExecutionStateRow ToStateRow(MachineRunRow row, int versionNumber) => new()
    {
        ExecutionId = row.ExecutionId,
        WorkflowId = row.WorkflowId,
        WorkflowVersion = versionNumber,
        Status = StatusOf(row),
        StartedAtUtc = row.GrantedAt ?? row.AdmittedAt,
        LastTransitionUtc = row.GrantedAt ?? row.AdmittedAt,
        TriggerSource = row.AutomationId is { } automation
            ? $"automation:{automation}"
            : row.StartKind == WorkflowStartKind.Manual ? "manual" : null,
    };
}
