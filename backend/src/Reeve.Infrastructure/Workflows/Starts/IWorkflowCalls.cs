#pragma warning disable RWMACHINE001

using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed record WorkflowCall(WorkflowStartCommand Command)
{
    public bool CancelsRun { get; init; }

    public CancellationToken HostStopping { get; init; }
}

internal abstract record WorkflowCallResult
{
    private WorkflowCallResult()
    {
    }

    public sealed record Completed(Guid ExecutionId, IReadOnlyDictionary<string, object?> Outputs) : WorkflowCallResult;

    public sealed record Failed(Guid ExecutionId, MachineFailure Failure) : WorkflowCallResult;

    public sealed record TimedOut(Guid ExecutionId, int? TimeoutSeconds) : WorkflowCallResult;

    public sealed record Cancelled(Guid ExecutionId) : WorkflowCallResult;

    public sealed record Parked(Guid ExecutionId) : WorkflowCallResult;

    public sealed record NotStarted(string Outcome, string Reason) : WorkflowCallResult;
}

internal interface IWorkflowCalls
{
    Task<WorkflowCallResult> CallAsync(WorkflowCall call, CancellationToken cancellationToken);
}
