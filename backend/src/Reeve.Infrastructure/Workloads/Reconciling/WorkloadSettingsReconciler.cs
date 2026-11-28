using Reeve.Cluster;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workloads.Reconciling;

public sealed class WorkloadSettingsReconciler(
    IWorkloadSettingsRefresh refresh,
    IWorkloadOrchestratorSettingsChanges changes) : IReconciler
{
    private long builds;
    public const string Type = "workload_settings";
    public string AggregateType => Type;

    public Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken) =>
        Task.FromResult(ResultOf(new WorkloadSettingsState(Interlocked.Increment(ref builds))));

    internal ReconcileResult ResultOf(WorkloadSettingsState state) => new(state)
    {
        Deferred = async (_, cancellationToken) =>
        {
            await refresh.RefreshAsync(cancellationToken).ConfigureAwait(false);
            await changes.ChangedAsync(cancellationToken).ConfigureAwait(false);
        },
    };
}
