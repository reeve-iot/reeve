namespace Reeve.Infrastructure.Workflows.Starts;

internal abstract record WorkflowStartResult
{
    private WorkflowStartResult()
    {
    }

    public sealed record Started(Guid ExecutionId) : WorkflowStartResult;

    public sealed record Queued(Guid ExecutionId) : WorkflowStartResult;

    public sealed record RestartPending(Guid ExecutionId) : WorkflowStartResult;

    public sealed record Cancelled(Guid ExecutionId) : WorkflowStartResult;

    public sealed record NotStarted(string Outcome, string Reason) : WorkflowStartResult;
}
