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
    private readonly Dictionary<(Guid WorkflowId, MachineNodePath Node), DateTimeOffset> open = [];
    private Task tail = Task.CompletedTask;

    public Task Published => tail;

    public void Append(MachineRunCommitted committed) => tail = PublishAfterAsync(tail, committed);

    private async Task PublishAfterAsync(Task previous, MachineRunCommitted committed)
    {
        await previous.ConfigureAwait(false);
        foreach (var happened in committed.Events)
        {
            await TellAsync(committed.Row, () => PublishAsync(committed.Row, happened)).ConfigureAwait(false);
        }

        var ended = committed.Events.OfType<RunFinished>().LastOrDefault();
        if (ended is not null || committed.Row.State == MachineRunState.Finished)
        {
            await CloseOpenAsync(committed.Row, ended).ConfigureAwait(false);
        }
    }

    private async Task TellAsync(MachineRunRow row, Func<Task> telling)
    {
        try
        {
            await telling().ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            LogNotPublished(logger, failure, row.WorkflowId, row.ExecutionId);
        }
    }

    private Task PublishAsync(MachineRunRow row, MachineEvent happened) => happened switch
    {
        NodeStarted started => StartedAsync(row, started),
        NodeFinished finished => FinishedAsync(row, finished),
        _ => Task.CompletedTask,
    };

    private Task StartedAsync(MachineRunRow row, NodeStarted started)
    {
        var workflowId = ViewerOf(row, started.CallStackJson);
        open[(workflowId, started.Node)] = started.At;
        return notifier.NotifyNodeStartedAsync(workflowId, row.ExecutionId, started.Node.NodeId, Values(null), CancellationToken.None);
    }

    private Task FinishedAsync(MachineRunRow row, NodeFinished finished)
    {
        var workflowId = ViewerOf(row, finished.CallStackJson);
        open.Remove((workflowId, finished.Node));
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

    private async Task CloseOpenAsync(MachineRunRow row, RunFinished? ended)
    {
        var interrupted = open.ToList();
        open.Clear();
        foreach (var ((workflowId, node), startedAt) in interrupted)
        {
            var endedAt = ended?.At ?? row.FinishedAt!.Value;
            var message = ended?.Message ?? EndingOf(row);
            await TellAsync(row, () => notifier.NotifyNodeFailedAsync(
                workflowId, row.ExecutionId, node.NodeId, Values(null), message,
                (long)(endedAt - startedAt).TotalMilliseconds, CancellationToken.None)).ConfigureAwait(false);
        }
    }

    private static string EndingOf(MachineRunRow row) => row.Outcome switch
    {
        MachineRunOutcome.Completed => "Workflow execution completed.",
        MachineRunOutcome.Failed => "Workflow execution failed.",
        MachineRunOutcome.Cancelled => "Workflow execution was cancelled.",
        MachineRunOutcome.TimedOut => "Workflow execution timed out.",
        _ => throw new InvalidOperationException($"Run {row.ExecutionId} finished with the outcome {row.Outcome}, which the live view does not know."),
    };

    private static Guid ViewerOf(MachineRunRow row, string? callStackJson)
    {
        if (callStackJson is null)
            return row.WorkflowId;

        using var calls = JsonDocument.Parse(callStackJson);
        return calls.RootElement[calls.RootElement.GetArrayLength() - 1].GetProperty("workflowId").GetGuid();
    }

    private static Dictionary<string, object?> Values(IReadOnlyDictionary<string, JsonElement>? values) =>
        values?.ToDictionary(pair => pair.Key, pair => (object?)pair.Value, StringComparer.Ordinal) ?? [];

    [LoggerMessage(Level = LogLevel.Warning, Message = "The live view of run {ExecutionId} of workflow {WorkflowId} was not told of a block: the run goes on.")]
    private static partial void LogNotPublished(ILogger logger, Exception failure, Guid workflowId, Guid executionId);
}
