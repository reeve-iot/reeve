namespace Reeve.Infrastructure.Workflows;

public sealed class WorkflowActiveRuns(WorkflowExecutionRuns runs)
{
    public Task<IReadOnlyList<Reeve.Application.Workflows.WorkflowExecutionStateRow>> ListNewestAsync(
        Guid workflowId, int take, CancellationToken cancellationToken) =>
        runs.ListAsync(new WorkflowExecutionFilter(workflowId, WorkflowRunCanceller.LiveStatuses), 1, take, cancellationToken);
}
