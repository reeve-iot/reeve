using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class StaleReplicas(IPoolReplicas inner, string stalePoolId, PoolReplica seen) : IPoolReplicas
{
    public PoolReplica? TryGetLocal(string poolId) =>
        string.Equals(poolId, stalePoolId, StringComparison.Ordinal) ? seen : inner.TryGetLocal(poolId);

    public PoolReplica? Find(PoolReplicaId replicaId) => inner.Find(replicaId);

    public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) =>
        inner.WaitForLocalAsync(poolId, cancellationToken);

    public void Abandon(PoolReplicaId replicaId, string reason) => inner.Abandon(replicaId, reason);
}
