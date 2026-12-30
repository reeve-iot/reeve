using Reeve.Application.Workflows;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;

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

    public static MachineRunStatuses StatusesOf(IReadOnlyCollection<WorkflowExecutionStateStatus> statuses)
    {
        var chosen = statuses.Select(StatusesOf).ToList();
        return new MachineRunStatuses
        {
            States = [.. chosen.SelectMany(status => status.States).Distinct()],
            ParkedKinds = [.. chosen.SelectMany(status => status.ParkedKinds).Distinct()],
            Outcomes = [.. chosen.SelectMany(status => status.Outcomes).Distinct()],
        };
    }

    private static MachineRunStatuses StatusesOf(WorkflowExecutionStateStatus status) => status switch
    {
        WorkflowExecutionStateStatus.Pending => new()
        {
            States = [MachineRunState.Admitted, MachineRunState.Queued, MachineRunState.RestartPending],
        },
        WorkflowExecutionStateStatus.Running => new() { States = [MachineRunState.Running] },
        WorkflowExecutionStateStatus.Sleeping => new() { ParkedKinds = [MachineRunParkedKind.Sleep] },
        WorkflowExecutionStateStatus.Suspended => new() { ParkedKinds = [MachineRunParkedKind.Trigger, MachineRunParkedKind.Recheck] },
        WorkflowExecutionStateStatus.Waiting => new(),
        WorkflowExecutionStateStatus.Completed => new() { Outcomes = [MachineRunOutcome.Completed] },
        WorkflowExecutionStateStatus.Failed => new() { Outcomes = [MachineRunOutcome.Failed, MachineRunOutcome.TimedOut] },
        WorkflowExecutionStateStatus.Cancelled => new() { Outcomes = [MachineRunOutcome.Cancelled] },
        _ => throw new InvalidOperationException($"The execution status {status} has no machine run states."),
    };

    public static WorkflowExecutionStateRow ToStateRow(MachineRunRow row, int versionNumber) => new()
    {
        ExecutionId = row.ExecutionId,
        WorkflowId = row.WorkflowId,
        WorkflowVersion = versionNumber,
        Status = StatusOf(row),
        StartedAtUtc = row.AdmittedAt,
        LastTransitionUtc = row.UpdatedAt,
        CompletedAtUtc = row.FinishedAt,
        TriggerSource = row.AutomationId is { } automation
            ? $"automation:{automation}"
            : row.StartKind == WorkflowStartKind.Manual ? "manual" : null,
    };

    public static WorkflowExecutionStateRow ToDetailRow(
        MachineRunRow row, RunImage image, WorkflowExecutionLog? history, int versionNumber)
    {
        var parkedAt = row.State == MachineRunState.Parked ? image.Pending : null;
        var state = ToStateRow(row, versionNumber);
        return state with
        {
            CurrentBlockPath = state.Status == WorkflowExecutionStateStatus.Pending ? string.Empty : BlockOf(image),
            WaitUntilUtc = DueOf(parkedAt),
            WaitForEventKey = KeyOf(parkedAt),
            FailureReason = state.Status == WorkflowExecutionStateStatus.Failed
                ? history?.FailureReason ?? history?.ErrorMessage ?? image.Ending?.Failure?.Message
                : history?.FailureReason,
            Version = checked((int)row.Revision),
        };
    }

    private static string BlockOf(RunImage image) => image.Pending switch
    {
        RunImageStarted started => started.Node.Segments[^1].Node,
        RunImageWaiting waiting => waiting.Node.Segments[^1].Node,
        _ => image.Ending?.Failure?.NodeId ?? string.Empty,
    };

    private static DateTimeOffset? DueOf(RunImagePending? pending) => pending switch
    {
        RunImageRestarting restarting => restarting.NotBefore,
        RunImageWaiting waiting => waiting.Spec switch
        {
            RunImageWaitSleep sleep => sleep.Time,
            RunImageWaitUntil until => until.Time,
            RunImageWaitRecheck => waiting.NextCheck,
            RunImageWaitTrigger trigger => waiting.Since + trigger.Timeout,
            _ => throw new InvalidOperationException($"A run waits for {waiting.Spec.GetType().Name}, which has no due time."),
        },
        _ => null,
    };

    private static string? KeyOf(RunImagePending? pending) => pending switch
    {
        RunImageWaiting { Spec: RunImageWaitTrigger trigger } => Joined(trigger.Keys),
        RunImageWaiting { Spec: RunImageWaitRecheck recheck } => Joined(recheck.Keys),
        _ => null,
    };

    private static string? Joined(IReadOnlyList<string> keys) => keys.Count == 0 ? null : string.Join(", ", keys);
}
