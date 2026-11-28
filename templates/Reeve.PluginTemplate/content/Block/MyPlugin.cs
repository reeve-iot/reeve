using Microsoft.Extensions.Logging;
using ReeveWorkflow.Abstractions;

namespace Acme.MyPlugin;

public sealed class MyPlugin : IWorkflowBlockPlugin
{
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        context.Logger.LogInformation("[MyPlugin] Executing block");
        IReadOnlyDictionary<string, object?> outputs = new Dictionary<string, object?>();
        return Task.FromResult(outputs);
    }
}
