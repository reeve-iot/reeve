using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Repositories.Sync;

public interface IRepositorySyncs
{
    Task<RepositorySyncResult> SyncAsync(
        RepositorySyncKind kind, Guid repositoryId, Guid? actorUserId, RepositorySyncTrigger trigger, CancellationToken cancellationToken);
}

internal sealed class RepositorySyncs(IBackendCluster cluster) : IRepositorySyncs
{
    public Task<RepositorySyncResult> SyncAsync(
        RepositorySyncKind kind, Guid repositoryId, Guid? actorUserId, RepositorySyncTrigger trigger, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return cluster.Grains
            .GetGrain<IRepositorySyncGrain>(new RepositorySyncTarget(kind, repositoryId).ToKey())
            .SyncAsync(actorUserId, trigger)
            .WaitAsync(cancellationToken);
    }
}
