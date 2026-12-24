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

    public IMachineRunStore Storing(IMachineRunStore store) => new Store(store, this);

    private static string Cut(string message)
    {
        if (message.Length <= MessageLimit)
            return message;
        return message[..(char.IsHighSurrogate(message[MessageLimit - 1]) ? MessageLimit - 1 : MessageLimit)];
    }

    private static WorkflowExecutionLogEntry Copy(WorkflowExecutionLogEntry entry) => new(
        entry.Id, entry.ExecutionLogId, entry.NodeId, entry.BlockTypeId, entry.Level, entry.Message, entry.DataJson,
        entry.IterationIndex, entry.CallStackJson, entry.Timestamp, entry.AttemptNumber);

    private sealed class Store(IMachineRunStore inner, WorkflowRunHttpCalls calls) : IMachineRunStore
    {
        public async Task<MachineRunCommitResult> CommitAsync(MachineRunCommit commit, CancellationToken cancellationToken = default)
        {
            var carried = calls.pending.Count;
            if (carried == 0 || commit.History is not { } history)
                return await inner.CommitAsync(commit, cancellationToken).ConfigureAwait(false);

            var batch = history.Batch with { Entries = [.. history.Batch.Entries, .. calls.pending.Select(Copy)] };
            var result = await inner.CommitAsync(commit with { History = history with { Batch = batch } }, cancellationToken)
                .ConfigureAwait(false);
            if (result is MachineRunCommitResult.Committed)
                calls.pending.RemoveRange(0, carried);
            return result;
        }

        public Task AdmitAsync(MachineRunAdmission admission, CancellationToken cancellationToken = default) =>
            inner.AdmitAsync(admission, cancellationToken);

        public Task<MachineRunDecision> DecideAsync(
            Guid executionId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default) =>
            inner.DecideAsync(executionId, now, opening, cancellationToken);

        public Task<MachineRunPromotion> PromoteAsync(
            Guid workflowId, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default) =>
            inner.PromoteAsync(workflowId, now, opening, cancellationToken);

        public Task<MachineRunCancellation> CancelPendingAsync(Guid executionId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            inner.CancelPendingAsync(executionId, now, cancellationToken);

        public Task<MachineRunSnapshot?> FindAsync(Guid executionId, CancellationToken cancellationToken = default) =>
            inner.FindAsync(executionId, cancellationToken);

        public Task<IReadOnlyList<MachineRunRow>> ListUnfinishedAsync(Guid? workflowId, CancellationToken cancellationToken = default) =>
            inner.ListUnfinishedAsync(workflowId, cancellationToken);

        public Task<MachineRunPage> ListAsync(MachineRunQuery query, CancellationToken cancellationToken = default) =>
            inner.ListAsync(query, cancellationToken);

        public Task<IReadOnlyList<MachineRunPinned>> FindPinnedAsync(
            IReadOnlyCollection<Guid>? versionIds, IReadOnlyCollection<Guid>? workflowIds, CancellationToken cancellationToken = default) =>
            inner.FindPinnedAsync(versionIds, workflowIds, cancellationToken);

        public Task<IReadOnlyList<MachineRunWaiter>> FindWaitersAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) =>
            inner.FindWaitersAsync(keys, cancellationToken);
    }
}
