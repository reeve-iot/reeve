#pragma warning disable RWMACHINE001
using Microsoft.Extensions.Logging;
using Reeve.Application.Automations;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowRunObserver(
    int warningBytes, WorkflowRunExecutionCount execution, IWorkflowRunMetrics metrics, IWorkflowExecutionNotifier notifier, ILogger logger)
    : IMachineRunObserver
{
    public const string WarningSetting = "Workflow:Engine:RunImageWarningBytes";

    private readonly WorkflowRunLiveView liveView = new(notifier, logger);

    private bool warned;

    public Guid? WorkflowId { get; private set; }

    public Task Published => liveView.Published;

    public WorkflowRunDebugger? Debugger { get; set; }

    public ValueTask CommittedAsync(MachineRunCommitted committed, CancellationToken cancellationToken)
    {
        WorkflowId = committed.Row.WorkflowId;
        if (!warned && committed.ImageSizeBytes > warningBytes)
        {
            warned = true;
            LogImageLarge(logger, committed.Row.WorkflowId, committed.Row.ExecutionId, committed.ImageSizeBytes, warningBytes, WarningSetting);
        }

        Count(committed.Row);
        liveView.Append(committed);
        Debugger?.Committed(committed);
        return ValueTask.CompletedTask;
    }

    private void Count(MachineRunRow row)
    {
        switch (row.State)
        {
            case MachineRunState.Running:
                execution.Executing();
                break;
            case MachineRunState.Parked:
                execution.NotExecuting();
                break;
            case MachineRunState.Finished:
                execution.NotExecuting();
                metrics.RunFinished(StatusOf(row), (row.FinishedAt!.Value - row.GrantedAt!.Value).TotalSeconds);
                break;
            default:
                throw new InvalidOperationException($"A commit moved run {row.ExecutionId} to {row.State}, which the observer does not know.");
        }
    }

    private static string StatusOf(MachineRunRow row) => row.Outcome switch
    {
        MachineRunOutcome.Completed => WorkflowRunStatusLabels.Succeeded,
        MachineRunOutcome.Failed => WorkflowRunStatusLabels.Failed,
        MachineRunOutcome.Cancelled => WorkflowRunStatusLabels.Cancelled,
        MachineRunOutcome.TimedOut => WorkflowRunStatusLabels.TimedOut,
        _ => throw new InvalidOperationException($"Run {row.ExecutionId} finished with the outcome {row.Outcome}, which the observer does not know."),
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The image of run {ExecutionId} of workflow {WorkflowId} is {SizeBytes} bytes, above the {ThresholdBytes} bytes of {Setting}. Every commit of the run writes it whole: reduce what the workflow keeps between blocks, or raise the setting.")]
    private static partial void LogImageLarge(ILogger logger, Guid workflowId, Guid executionId, int sizeBytes, int thresholdBytes, string setting);
}
