#pragma warning disable RWMACHINE001
using Microsoft.Extensions.Logging;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowRunObserver(int warningBytes, ILogger logger) : IMachineRunObserver
{
    public const string WarningSetting = "Workflow:Engine:RunImageWarningBytes";

    private bool warned;

    public Guid? WorkflowId { get; private set; }

    public ValueTask CommittedAsync(MachineRunCommitted committed, CancellationToken cancellationToken)
    {
        WorkflowId = committed.Row.WorkflowId;
        if (!warned && committed.ImageSizeBytes > warningBytes)
        {
            warned = true;
            LogImageLarge(logger, committed.Row.WorkflowId, committed.Row.ExecutionId, committed.ImageSizeBytes, warningBytes, WarningSetting);
        }

        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The image of run {ExecutionId} of workflow {WorkflowId} is {SizeBytes} bytes, above the {ThresholdBytes} bytes of {Setting}. Every commit of the run writes it whole: reduce what the workflow keeps between blocks, or raise the setting.")]
    private static partial void LogImageLarge(ILogger logger, Guid workflowId, Guid executionId, int sizeBytes, int thresholdBytes, string setting);
}
