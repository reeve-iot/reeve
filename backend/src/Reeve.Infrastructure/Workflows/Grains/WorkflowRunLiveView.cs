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

    private readonly Dictionary<MachineNodePath, DateTimeOffset> open = [];
    private Task tail = Task.CompletedTask;

    public Task Published => tail;

    public void Append(MachineRunCommitted committed) => tail = PublishAfterAsync(tail, committed);

    private async Task PublishAfterAsync(Task previous, MachineRunCommitted committed)
    {
        await previous.ConfigureAwait(false);
        foreach (var happened in committed.Events)
        {
            try
            {
                await PublishAsync(committed.Row, happened).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                LogNotPublished(logger, failure, committed.Row.WorkflowId, committed.Row.ExecutionId);
            }
        }
    }

    private Task PublishAsync(MachineRunRow row, MachineEvent happened) => happened switch
    {
        NodeStarted started => StartedAsync(row, started),
        NodeFinished finished => FinishedAsync(row, finished),
        RunFinished ended => InterruptedAsync(row, ended),
        _ => Task.CompletedTask,
    };

    private Task StartedAsync(MachineRunRow row, NodeStarted started)
    {
        if (ViewerOf(row, started.Node) is not { } workflowId)
            return Task.CompletedTask;

        open[started.Node] = started.At;
        return notifier.NotifyNodeStartedAsync(workflowId, row.ExecutionId, started.Node.NodeId, Values(null), CancellationToken.None);
    }

    private Task FinishedAsync(MachineRunRow row, NodeFinished finished)
    {
        if (ViewerOf(row, finished.Node) is not { } workflowId)
            return Task.CompletedTask;

        open.Remove(finished.Node);
        return finished.Status switch
        {
            WorkflowExecutionStepStatus.Succeeded or WorkflowExecutionStepStatus.Skipped => notifier.NotifyNodeCompletedAsync(
                workflowId, row.ExecutionId, finished.Node.NodeId, Values(finished.Inputs), Values(finished.Outputs),
                finished.DurationMs, CancellationToken.None),
            WorkflowExecutionStepStatus.Failed => notifier.NotifyNodeFailedAsync(
                workflowId, row.ExecutionId, finished.Node.NodeId, Values(finished.Inputs),
                finished.Error?.Message ?? string.Empty, finished.DurationMs, CancellationToken.None),
            _ => throw new InvalidOperationException($"Node '{finished.Node}' ended as {finished.Status}, which the live view does not know."),
        };
    }

    private async Task InterruptedAsync(MachineRunRow row, RunFinished ended)
    {
        var interrupted = open.ToList();
        open.Clear();
        foreach (var (node, startedAt) in interrupted)
        {
            await notifier.NotifyNodeFailedAsync(
                row.WorkflowId, row.ExecutionId, node.NodeId, Values(null), ended.Message ?? string.Empty,
                (long)(ended.At - startedAt).TotalMilliseconds, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static Guid? ViewerOf(MachineRunRow row, MachineNodePath node) =>
        node.Segments.Any(segment => segment.Branch == CalleeBranch) ? null : row.WorkflowId;

    private static Dictionary<string, object?> Values(IReadOnlyDictionary<string, JsonElement>? values) =>
        values?.ToDictionary(pair => pair.Key, pair => (object?)pair.Value, StringComparer.Ordinal) ?? [];

    [LoggerMessage(Level = LogLevel.Warning, Message = "The live view of run {ExecutionId} of workflow {WorkflowId} was not told of a block: the run goes on.")]
    private static partial void LogNotPublished(ILogger logger, Exception failure, Guid workflowId, Guid executionId);
}
