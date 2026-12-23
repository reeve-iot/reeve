#pragma warning disable RWMACHINE001
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows;

public enum WorkflowRunCancelOutcome
{
    Cancelled,
    NotFound,
    AlreadyEnded,
    ChangedConcurrently,
}

public sealed record WorkflowRunCancelResult(WorkflowRunCancelOutcome Outcome, WorkflowExecutionStateStatus? EndedStatus = null);

public sealed class WorkflowRunCanceller(IMachineRunStore machineRuns, IBackendCluster cluster)
{
    public static IReadOnlyList<WorkflowExecutionStateStatus> LiveStatuses { get; } =
    [
        WorkflowExecutionStateStatus.Pending,
        WorkflowExecutionStateStatus.Running,
        WorkflowExecutionStateStatus.Sleeping,
        WorkflowExecutionStateStatus.Waiting,
        WorkflowExecutionStateStatus.Suspended,
    ];

    public async Task<WorkflowRunCancelResult> CancelAsync(Guid executionId, Guid? ofWorkflowId, CancellationToken cancellationToken)
    {
        if (await machineRuns.FindAsync(executionId, cancellationToken).ConfigureAwait(false) is not { Row: var row }
            || (ofWorkflowId is { } workflowId && row.WorkflowId != workflowId))
            return new WorkflowRunCancelResult(WorkflowRunCancelOutcome.NotFound);

        var answer = await cluster.Grains.GetGrain<IWorkflowGrain>(row.WorkflowId).Cancel(row.ExecutionId).ConfigureAwait(false);
        return answer switch
        {
            WorkflowCancelAnswer.Cancelled or WorkflowCancelAnswer.ForwardedToRun =>
                new WorkflowRunCancelResult(WorkflowRunCancelOutcome.Cancelled),
            WorkflowCancelAnswer.AlreadyFinished when row.State == MachineRunState.Finished =>
                new WorkflowRunCancelResult(WorkflowRunCancelOutcome.AlreadyEnded, MachineRunViews.StatusOf(row)),
            WorkflowCancelAnswer.AlreadyFinished => new WorkflowRunCancelResult(WorkflowRunCancelOutcome.ChangedConcurrently),
            WorkflowCancelAnswer.Missing => new WorkflowRunCancelResult(WorkflowRunCancelOutcome.NotFound),
            _ => throw new InvalidOperationException($"Unknown workflow cancel answer {answer}."),
        };
    }
}
