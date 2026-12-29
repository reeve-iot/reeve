using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunHttpCalls(Guid executionId)
{
    private const int MessageLimit = 4000;

    private readonly List<WorkflowExecutionLogEntry> pending = [];
    private NodeStarted? started;

    public void Started(NodeStarted node) => started = node;

    public void Add(IReadOnlyList<RecordedHttpCall> calls, int? iterationIndex)
    {
        foreach (var call in calls)
        {
            var node = started ?? throw new InvalidOperationException(
                $"Run {executionId} made an HTTP call in a block whose start no commit reported.");
            pending.Add(new WorkflowExecutionLogEntry(
                Guid.NewGuid(), executionId, call.NodeId, call.BlockTypeId, call.Level, Cut(call.Message), call.DataJson,
                iterationIndex, node.CallStackJson, call.RecordedAt, node.Attempt));
        }
    }

    public async Task<MachineRunCommitResult> CommitAsync(
        IMachineRunStore store, MachineRunCommit commit, CancellationToken cancellationToken)
    {
        var carried = pending.Count;
        if (carried == 0 || commit.History is not { } history)
            return await store.CommitAsync(commit, cancellationToken).ConfigureAwait(false);

        var batch = history.Batch with { Entries = [.. history.Batch.Entries, .. pending.Select(Copy)] };
        var result = await store.CommitAsync(commit with { History = history with { Batch = batch } }, cancellationToken)
            .ConfigureAwait(false);
        if (result is MachineRunCommitResult.Committed)
            pending.RemoveRange(0, carried);
        return result;
    }

    private static string Cut(string message)
    {
        if (message.Length <= MessageLimit)
            return message;
        return message[..(char.IsHighSurrogate(message[MessageLimit - 1]) ? MessageLimit - 1 : MessageLimit)];
    }

    private static WorkflowExecutionLogEntry Copy(WorkflowExecutionLogEntry entry) => new(
        entry.Id, entry.ExecutionLogId, entry.NodeId, entry.BlockTypeId, entry.Level, entry.Message, entry.DataJson,
        entry.IterationIndex, entry.CallStackJson, entry.Timestamp, entry.AttemptNumber);
}
