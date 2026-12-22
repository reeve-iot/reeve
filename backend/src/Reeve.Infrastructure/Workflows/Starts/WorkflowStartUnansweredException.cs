namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed class WorkflowStartUnansweredException(Guid workflowId, Guid executionId, Exception? inner)
    : Exception(
        $"Run {executionId} of workflow '{workflowId}' is stored, and the workflow did not say whether it starts. "
        + "The workflow's backstop decides it, so do not start the workflow again; look the run up in its history.",
        inner)
{
    public Guid WorkflowId { get; } = workflowId;

    public Guid ExecutionId { get; } = executionId;
}
