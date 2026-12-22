namespace Reeve.Application.Workflows;

public sealed record ManualWorkflowRun(
    Guid WorkflowId, IReadOnlyDictionary<string, object?> Arguments, bool RecordLogEntries);

public interface IManualWorkflowRuns
{
    Task<IReadOnlyDictionary<string, object?>> RunAsync(ManualWorkflowRun run, CancellationToken cancellationToken);
}
