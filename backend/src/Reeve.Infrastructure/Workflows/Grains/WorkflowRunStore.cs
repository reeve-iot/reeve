using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunStore(IMachineRunStore inner, WorkflowRunHttpCalls httpCalls, WorkflowRunWaitAttachments wait, WorkflowRunMemory memory)
    : IMachineRunStore
{
    public async Task<MachineRunCommitResult> CommitAsync(MachineRunCommit commit, CancellationToken cancellationToken = default)
    {
        var result = await httpCalls.CommitAsync(inner, commit, cancellationToken).ConfigureAwait(false);
        memory.Committed(commit, result);
        await wait.CommittedAsync(commit.Target, result).ConfigureAwait(false);
        return result;
    }

    public async Task<MachineRunSnapshot?> FindAsync(Guid executionId, CancellationToken cancellationToken = default)
    {
        var snapshot = await inner.FindAsync(executionId, cancellationToken).ConfigureAwait(false);
        memory.Read(snapshot);
        wait.Read(snapshot?.Row);
        return snapshot;
    }

    public Task<MachineRunDecision> StartAsync(
        MachineRunAdmission admission, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, CancellationToken cancellationToken = default) =>
        inner.StartAsync(admission, now, opening, cancellationToken);

    public Task<MachineRunDecision> StartAsync(
        MachineRunAdmission admission, DateTimeOffset now, Func<MachineRunSnapshot, MachineRunHistory> opening, MachineWorkflowBook? book,
        CancellationToken cancellationToken) =>
        inner.StartAsync(admission, now, opening, book, cancellationToken);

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
