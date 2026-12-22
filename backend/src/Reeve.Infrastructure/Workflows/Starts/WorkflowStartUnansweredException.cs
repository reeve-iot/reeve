namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed class WorkflowStartUnansweredException : Exception
{
    private WorkflowStartUnansweredException(Guid workflowId, Guid executionId, string message, Exception? inner)
        : base(message, inner)
    {
        WorkflowId = workflowId;
        ExecutionId = executionId;
    }

    public Guid WorkflowId { get; }

    public Guid ExecutionId { get; }

    public static WorkflowStartUnansweredException AdmitFailed(Guid workflowId, Guid executionId, Exception fault) => new(
        workflowId,
        executionId,
        $"Run {executionId} of workflow '{workflowId}' is stored, and the workflow did not say whether it starts. "
        + "The workflow's backstop decides it, so do not start the workflow again; look the run up in its history. "
        + "A queued run appears there once it gets a place, and one that never does was refused by the budget or cancelled "
        + "while it waited.",
        fault);

    public static WorkflowStartUnansweredException RunGone(Guid workflowId, Guid executionId) => new(
        workflowId,
        executionId,
        $"Run {executionId} of workflow '{workflowId}' did not start: the workflow no longer holds it, so it was refused "
        + "or removed. The workflow may be started again.",
        null);
}
