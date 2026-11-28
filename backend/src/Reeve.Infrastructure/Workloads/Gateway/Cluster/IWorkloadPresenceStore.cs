namespace Reeve.Infrastructure.Workloads.Gateway.Cluster;

public interface IWorkloadPresenceStore
{
    ValueTask UpsertAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default);

    ValueTask<bool> UpsertIfSessionAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default);

    ValueTask<bool> TryCreateAsync(WorkloadPresenceEntry entry, CancellationToken cancellationToken = default);

    ValueTask<WorkloadPresenceEntry?> TryGetAsync(Guid instanceId, CancellationToken cancellationToken = default);

    ValueTask<IReadOnlyList<WorkloadPresenceEntry>> GetAllAsync(CancellationToken cancellationToken = default);

    ValueTask RemoveAsync(Guid instanceId, CancellationToken cancellationToken = default);

    ValueTask<bool> RemoveIfSessionAsync(Guid instanceId, Guid sessionId, CancellationToken cancellationToken = default);
}
