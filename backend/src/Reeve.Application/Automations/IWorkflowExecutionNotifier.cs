namespace Reeve.Application.Automations;

public interface IWorkflowExecutionNotifier
{
    Task NotifyNodeStartedAsync(
        Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs,
        CancellationToken cancellationToken = default);

    Task NotifyNodeCompletedAsync(
        Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs,
        IReadOnlyDictionary<string, object?> outputs, long durationMs, CancellationToken cancellationToken = default);

    Task NotifyNodeFailedAsync(
        Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs,
        string error, long durationMs, CancellationToken cancellationToken = default);
}
