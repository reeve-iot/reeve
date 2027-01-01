using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Workflows.Grains;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows.Waking;

internal interface IHelperWaitingRuns
{
    Task AskAsync(IReadOnlyCollection<Guid> helperIds, CancellationToken cancellationToken);
}

internal sealed class HelperWaitingRuns(IMachineRunStore store, IBackendCluster cluster, WorkflowRunCalls calls) : IHelperWaitingRuns
{
    public async Task AskAsync(IReadOnlyCollection<Guid> helperIds, CancellationToken cancellationToken)
    {
        var waiters = await store.FindWaitersAsync([.. helperIds.Select(HelperWaitKey.Of)], cancellationToken).ConfigureAwait(false);
        foreach (var waiter in waiters.DistinctBy(waiter => waiter.ExecutionId))
        {
            calls.Deliver(
                cluster.Grains.GetGrain<IWorkflowRunGrain>(waiter.ExecutionId),
                waiter.ExecutionId,
                new WorkflowRunDelivery(waiter.Key, waiter.WaitSequence, null, null));
        }
    }
}
