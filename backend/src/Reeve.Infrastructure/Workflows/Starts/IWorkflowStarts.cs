namespace Reeve.Infrastructure.Workflows.Starts;

internal interface IWorkflowStarts
{
    Task<WorkflowStartResult> StartAsync(WorkflowStartCommand command, CancellationToken cancellationToken);
}
