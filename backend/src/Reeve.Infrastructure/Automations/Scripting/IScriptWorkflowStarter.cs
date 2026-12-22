using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Automations.Scripting;

internal sealed record ScriptWorkflowStart(
    Guid WorkflowId, IReadOnlyDictionary<string, object?>? Inputs, Guid ParentExecutionId, IReadOnlyList<Guid> StartChain);

internal interface IScriptWorkflowStarter
{
    Task<WorkflowStartAnswer> StartAsync(ScriptWorkflowStart start, ILogger logger, CancellationToken cancellationToken);
}
