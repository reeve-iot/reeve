namespace Reeve.Application.Workflows;

public enum WorkflowStartUnansweredKind
{
    Undecided,
    RunGone,
    NotStored,
}

public sealed class WorkflowStartUnansweredException : Exception
{
    private WorkflowStartUnansweredException(
        WorkflowStartUnansweredKind kind, Guid workflowId, Guid executionId, string message, Exception? inner)
        : base(message, inner)
    {
        Kind = kind;
        WorkflowId = workflowId;
        ExecutionId = executionId;
    }

    public WorkflowStartUnansweredKind Kind { get; }

    public string Code => Kind switch
    {
        WorkflowStartUnansweredKind.Undecided => "workflow_start_undecided",
        WorkflowStartUnansweredKind.RunGone => "workflow_run_gone",
        WorkflowStartUnansweredKind.NotStored => "workflow_start_not_stored",
        _ => throw new InvalidOperationException($"Unknown unanswered start {Kind}."),
    };

    public Guid WorkflowId { get; }

    public Guid ExecutionId { get; }

    public static WorkflowStartUnansweredException OutcomeUnknown(Guid workflowId, Guid executionId, Exception fault) => new(
        WorkflowStartUnansweredKind.Undecided,
        workflowId,
        executionId,
        $"The start of run {executionId} of workflow '{workflowId}' gave no answer, so the run may be stored. "
        + "The workflow's backstop drives a stored run within about a minute, so do not start the workflow again before you have "
        + "looked the run up in its history. A queued run appears there once it gets a place, and one that never does was not "
        + "stored, was refused by the budget or was cancelled while it waited.",
        fault);

    public static WorkflowStartUnansweredException NotStored(Guid workflowId, Guid executionId) => new(
        WorkflowStartUnansweredKind.NotStored,
        workflowId,
        executionId,
        $"Run {executionId} of workflow '{workflowId}' could not be stored and does not start. The server's log says why. "
        + "The workflow may be started again.",
        null);

    public static WorkflowStartUnansweredException RunGone(Guid workflowId, Guid executionId) => new(
        WorkflowStartUnansweredKind.RunGone,
        workflowId,
        executionId,
        $"Run {executionId} of workflow '{workflowId}' did not start: the workflow no longer holds it, so it was refused "
        + "or removed. The workflow may be started again.",
        null);
}
