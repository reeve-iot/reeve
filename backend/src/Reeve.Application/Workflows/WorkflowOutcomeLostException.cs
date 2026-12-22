namespace Reeve.Application.Workflows;

public sealed class WorkflowOutcomeLostException(Guid workflowId, Guid executionId, Exception? inner) : Exception(
    $"The outcome of run {executionId} of workflow '{workflowId}' was lost. The run may still be going: look it up in "
    + "the history of the workflow, where a queued run appears once it gets a place, and do not assume it did nothing.",
    inner)
{
    public const string ErrorCode = "child_outcome_lost";

    public Guid WorkflowId { get; } = workflowId;

    public Guid ExecutionId { get; } = executionId;
}
