#pragma warning disable RWMACHINE001
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal static partial class WorkflowRunEndLog
{
    public static void Write(ILogger logger, MachineRunCommitted committed)
    {
        var row = committed.Row;
        var automation = row.AutomationId is { } id ? $" (automation {id})" : "";
        var failure = committed.Events.OfType<RunFinished>().LastOrDefault(finished => !finished.WillRetry)?.Failure;
        switch (row.Outcome)
        {
            case MachineRunOutcome.Completed:
                break;
            case MachineRunOutcome.Cancelled:
                LogCancelled(logger, row.ExecutionId, row.WorkflowId, automation);
                break;
            case MachineRunOutcome.TimedOut:
                LogTimedOut(logger, row.ExecutionId, row.WorkflowId, automation);
                break;
            case MachineRunOutcome.Failed when failure is not null:
                Failed(logger, row, automation, OriginOf(committed, failure));
                break;
            case MachineRunOutcome.Failed:
                LogFailedByName(logger, row.ExecutionId, row.WorkflowId, automation);
                break;
            default:
                throw new InvalidOperationException($"Run {row.ExecutionId} finished with the outcome {row.Outcome}, which the log does not know.");
        }
    }

    private static MachineFailure OriginOf(MachineRunCommitted committed, MachineFailure failure)
    {
        if (failure.ExceptionType != nameof(WorkflowNodeExecutionException))
            return failure;

        var origin = (from finished in committed.Events.OfType<NodeFinished>()
                where finished.Status == WorkflowExecutionStepStatus.Failed && finished.Error is not null
                let note = NodeErrorNote.Read(committed.Row.ExecutionId, finished.Error.ErrorJson)
                where note.ExceptionType != nameof(WorkflowNodeExecutionException)
                select failure with
                {
                    NodeId = finished.Node.NodeId,
                    BlockTypeId = finished.BlockTypeId,
                    ExceptionType = note.ExceptionType,
                })
            .LastOrDefault();
        return origin is not null
            && RunFailureTargets.Of(origin.Code, origin.ExceptionType, origin.Message) != RunFailureTarget.Other
                ? origin
                : failure;
    }

    private static void Failed(ILogger logger, MachineRunRow row, string automation, MachineFailure failure)
    {
        switch (RunFailureTargets.Of(failure.Code, failure.ExceptionType, failure.Message))
        {
            case RunFailureTarget.Removed:
                LogTargetRemoved(logger, row.ExecutionId, row.WorkflowId, automation, failure.NodeId, failure.Message);
                break;
            case RunFailureTarget.Offline:
                LogTargetOffline(logger, row.ExecutionId, row.WorkflowId, automation, failure.NodeId, failure.Message);
                break;
            case RunFailureTarget.Other:
                LogFailed(logger, row.ExecutionId, row.WorkflowId, automation, failure.NodeId, failure.BlockTypeId, failure.Code, failure.Message);
                break;
            default:
                throw new InvalidOperationException($"Run {row.ExecutionId} failed on a target the log does not know.");
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {ExecutionId} of workflow {WorkflowId}{Automation} was cancelled before it finished.")]
    private static partial void LogCancelled(ILogger logger, Guid executionId, Guid workflowId, string automation);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {ExecutionId} of workflow {WorkflowId}{Automation} was stopped by its timeout.")]
    private static partial void LogTimedOut(ILogger logger, Guid executionId, Guid workflowId, string automation);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {ExecutionId} of workflow {WorkflowId}{Automation} failed at node {NodeId}: {Reason} Re-point or remove the reference in the automation, or in the scene it activates.")]
    private static partial void LogTargetRemoved(ILogger logger, Guid executionId, Guid workflowId, string automation, string? nodeId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Run {ExecutionId} of workflow {WorkflowId}{Automation} failed at node {NodeId}: {Reason}")]
    private static partial void LogTargetOffline(ILogger logger, Guid executionId, Guid workflowId, string automation, string? nodeId, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {ExecutionId} of workflow {WorkflowId}{Automation} failed at node {NodeId} ({BlockTypeId}) with {Code}: {Reason}")]
    private static partial void LogFailed(ILogger logger, Guid executionId, Guid workflowId, string automation, string? nodeId, string? blockTypeId, string code, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {ExecutionId} of workflow {WorkflowId}{Automation} failed; the run history says why.")]
    private static partial void LogFailedByName(ILogger logger, Guid executionId, Guid workflowId, string automation);
}
