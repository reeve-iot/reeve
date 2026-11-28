namespace Reeve.Application.Workflows;

public sealed record LiveBlockRun(Guid ExecutionId, Guid WorkflowId, string? WorkflowName, WorkflowExecutionStateStatus Status);

public interface ILiveRunsUsingBlocks
{
    Task<IReadOnlyList<LiveBlockRun>> ListAsync(IReadOnlyCollection<string> blockTypeIds, CancellationToken cancellationToken);
}
