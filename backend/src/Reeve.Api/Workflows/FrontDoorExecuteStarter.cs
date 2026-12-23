#pragma warning disable RWMACHINE001

using Reeve.Application.Workflows;
using ReeveWorkflow.AspNetCore;

namespace Reeve.Api.Workflows;

internal sealed class FrontDoorExecuteStarter(IManualWorkflowRuns runs) : IWorkflowExecuteStarter
{
    public static void Register(IServiceCollection services) =>
        services.AddSingleton<IWorkflowExecuteStarter, FrontDoorExecuteStarter>();

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        WorkflowExecuteStart start, CancellationToken cancellationToken) =>
        runs.RunAsync(
            new ManualWorkflowRun(
                start.WorkflowId, start.InputParameters ?? new Dictionary<string, object?>(), start.RecordLogEntries),
            cancellationToken);
}
