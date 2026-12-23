#pragma warning disable RWMACHINE001

using Microsoft.Extensions.Hosting;
using Reeve.Application.Workflows;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Starts;

internal sealed class ManualWorkflowRuns(IWorkflowCalls calls, IHostApplicationLifetime host) : IManualWorkflowRuns
{
    public async Task<IReadOnlyDictionary<string, object?>> RunAsync(ManualWorkflowRun run, CancellationToken cancellationToken)
    {
        var command = new WorkflowStartCommand(run.WorkflowId)
        {
            Arguments = run.Arguments,
            RecordLogEntries = run.RecordLogEntries,
        };
        WorkflowCallResult result;
        try
        {
            result = await calls.CallAsync(new WorkflowCall(command) { CancelsRun = true, HostStopping = host.ApplicationStopping }, cancellationToken);
        }
        catch (WorkflowStartRefusedException refused) when (refused.Code == MachineKernelRules.RunEndsAtStart)
        {
            throw new WorkflowValidationException(refused.Message);
        }

        return result switch
        {
            WorkflowCallResult.Completed completed => completed.Outputs,
            WorkflowCallResult.Failed or WorkflowCallResult.TimedOut or WorkflowCallResult.Parked
                or WorkflowCallResult.NotStarted => new Dictionary<string, object?>(),
            WorkflowCallResult.Cancelled cancelled =>
                throw new WorkflowRunCancelledException(run.WorkflowId, cancelled.ExecutionId),
            _ => throw new InvalidOperationException($"Unknown workflow call result {result}."),
        };
    }
}
