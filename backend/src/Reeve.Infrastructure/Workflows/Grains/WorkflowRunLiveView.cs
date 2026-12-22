#pragma warning disable RWMACHINE001
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Automations;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowRunLiveView(IWorkflowExecutionNotifier notifier, ILogger logger)
{
    private const string CalleeBranch = "callee";

    public async Task PublishAsync(MachineRunCommitted committed, CancellationToken cancellationToken)
    {
        foreach (var happened in committed.Events)
        {
            try
            {
                await PublishAsync(committed.Row, happened, cancellationToken);
            }
            catch (Exception failure)
            {
                LogNotPublished(logger, failure, committed.Row.WorkflowId, committed.Row.ExecutionId);
            }
        }
    }

    private Task PublishAsync(MachineRunRow row, MachineEvent happened, CancellationToken cancellationToken) => happened switch
    {
        NodeStarted started => StartedAsync(row, started.Node, cancellationToken),
        NodeFinished finished => FinishedAsync(row, finished, cancellationToken),
        _ => Task.CompletedTask,
    };

    private Task StartedAsync(MachineRunRow row, MachineNodePath node, CancellationToken cancellationToken) =>
        ViewerOf(row, node) is { } workflowId
            ? notifier.NotifyNodeStartedAsync(workflowId, row.ExecutionId, node.NodeId, Values(null), cancellationToken)
            : Task.CompletedTask;

    private Task FinishedAsync(MachineRunRow row, NodeFinished finished, CancellationToken cancellationToken)
    {
        if (ViewerOf(row, finished.Node) is not { } workflowId)
            return Task.CompletedTask;

        return finished.Status switch
        {
            WorkflowExecutionStepStatus.Succeeded or WorkflowExecutionStepStatus.Skipped => notifier.NotifyNodeCompletedAsync(
                workflowId, row.ExecutionId, finished.Node.NodeId, Values(finished.Inputs), Values(finished.Outputs),
                finished.DurationMs, cancellationToken),
            WorkflowExecutionStepStatus.Failed => notifier.NotifyNodeFailedAsync(
                workflowId, row.ExecutionId, finished.Node.NodeId, Values(finished.Inputs),
                finished.Error?.Message ?? string.Empty, finished.DurationMs, cancellationToken),
            _ => throw new InvalidOperationException($"Node '{finished.Node}' ended as {finished.Status}, which the live view does not know."),
        };
    }

    private static Guid? ViewerOf(MachineRunRow row, MachineNodePath node) =>
        node.Segments.Any(segment => segment.Branch == CalleeBranch) ? null : row.WorkflowId;

    private static Dictionary<string, object?> Values(IReadOnlyDictionary<string, JsonElement>? values) =>
        values?.ToDictionary(pair => pair.Key, pair => (object?)pair.Value, StringComparer.Ordinal) ?? [];

    [LoggerMessage(Level = LogLevel.Warning, Message = "The live view of run {ExecutionId} of workflow {WorkflowId} was not told of a block: the run goes on.")]
    private static partial void LogNotPublished(ILogger logger, Exception failure, Guid workflowId, Guid executionId);
}
