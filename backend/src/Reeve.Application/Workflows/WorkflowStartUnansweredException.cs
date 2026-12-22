namespace Reeve.Application.Workflows;

public enum WorkflowStartUnansweredKind
{
    Undecided,
    RunGone,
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
        _ => throw new InvalidOperationException($"Unknown unanswered start {Kind}."),
    };

    public Guid WorkflowId { get; }

    public Guid ExecutionId { get; }

    public static WorkflowStartUnansweredException AdmitFailed(Guid workflowId, Guid executionId, Exception fault) => new(
        WorkflowStartUnansweredKind.Undecided,
        workflowId,
        executionId,
        $"Run {executionId} of workflow '{workflowId}' is stored, and the workflow did not say whether it starts. "
        + "The workflow's backstop decides it, so do not start the workflow again; look the run up in its history. "
        + "A queued run appears there once it gets a place, and one that never does was refused by the budget or cancelled "
        + "while it waited.",
        fault);

    public static WorkflowStartUnansweredException RunGone(Guid workflowId, Guid executionId) => new(
        WorkflowStartUnansweredKind.RunGone,
        workflowId,
        executionId,
        $"Run {executionId} of workflow '{workflowId}' did not start: the workflow no longer holds it, so it was refused "
        + "or removed. The workflow may be started again.",
        null);
}
