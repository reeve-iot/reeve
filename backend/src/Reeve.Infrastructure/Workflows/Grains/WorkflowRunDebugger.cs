#pragma warning disable RWMACHINE001

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Workflows.Debugging;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowRunDebugger(IWorkflowDebugSessionGrain session, Guid executionId, ILogger logger)
{
    private const int MaxPayloadBytes = 1024 * 1024;

    private readonly Lock gate = new();
    private Task tail = Task.CompletedTask;
    private MachineNodePath? held;
    private bool announced;
    private bool over;

    public bool Active
    {
        get
        {
            lock (gate)
            {
                return !over;
            }
        }
    }

    public void Announced(MachineDebugPause? pause)
    {
        if (pause is null)
        {
            return;
        }

        lock (gate)
        {
            if (over)
            {
                return;
            }

            held = pause.Node;
            announced = true;
            var report = new WorkflowDebugPauseReport(pause.Node.NodeId, pause.Since, pause.OrphanDeadline, Variables(pause.Snapshot));
            Report(() => session.Paused(report));
        }
    }

    public void Committed(MachineRunCommitted committed)
    {
        lock (gate)
        {
            if (over)
            {
                return;
            }

            var ending = EndingOf(committed);
            ReportOutputs(committed.Events);
            if (ending is { } ended)
            {
                over = true;
                Report(() => session.Ended(ended.Ending, ended.At));
                return;
            }

            if (announced)
            {
                announced = false;
                Report(session.PauseEnded);
            }
        }
    }

    public void Close()
    {
        lock (gate)
        {
            if (over)
            {
                return;
            }

            over = true;
            Report(session.Detached);
        }
    }

    public static string Cut(string json)
    {
        var size = Encoding.UTF8.GetByteCount(json);
        return size <= MaxPayloadBytes
            ? json
            : new JsonObject { ["_truncated"] = true, ["_original_size_bytes"] = size }.ToJsonString();
    }

    private static (WorkflowDebugEnding Ending, DateTimeOffset At)? EndingOf(MachineRunCommitted committed)
    {
        if (committed.Events.OfType<RunFinished>().FirstOrDefault() is { } finished)
        {
            return (WorkflowDebugEndings.Of(finished.Status), finished.At);
        }

        return committed.Row.State == MachineRunState.Finished
            ? (WorkflowDebugEndings.Of(committed.Row), committed.Row.FinishedAt!.Value)
            : null;
    }

    private void ReportOutputs(IReadOnlyList<MachineEvent> events)
    {
        foreach (var finished in events.OfType<NodeFinished>())
        {
            if (finished.Node != held || finished.Outputs is not { } outputs)
            {
                continue;
            }

            held = null;
            var nodeId = finished.Node.NodeId;
            var json = Cut(Sanitized(outputs));
            Report(() => session.NodeFinished(nodeId, json));
        }
    }

    private static string Sanitized(IReadOnlyDictionary<string, JsonElement> outputs) => PayloadSanitizer.SerializeAndSanitize(
        outputs.ToDictionary(output => output.Key, output => (object?)output.Value, StringComparer.Ordinal),
        MachineDebugger.SnapshotValueBudgetBytes) ?? "{}";

    private static string Variables(MachineDebugSnapshot snapshot)
    {
        var variables = new JsonObject();
        foreach (var (node, outputs) in snapshot.Outputs)
        {
            var ports = new JsonObject();
            foreach (var (port, value) in outputs)
            {
                ports[port] = JsonSerializer.SerializeToNode(value);
            }

            variables[node.NodeId] = ports;
        }

        return Cut(variables.ToJsonString());
    }

    private void Report(Func<Task> report) => tail = ReportAfterAsync(tail, report);

    private async Task ReportAfterAsync(Task previous, Func<Task> report)
    {
        await previous.ConfigureAwait(false);
        try
        {
            await report().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogNotReported(logger, exception, executionId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The debug session of the workflow run {ExecutionId} was not told what the run did; the run goes on.")]
    private static partial void LogNotReported(ILogger logger, Exception exception, Guid executionId);
}
