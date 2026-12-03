namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Feeds;

internal sealed class LazyPoolReplicas(Func<IPoolReplicas> resolve) : IPoolReplicas
{
    private readonly Lazy<IPoolReplicas> replicas = new(resolve, LazyThreadSafetyMode.ExecutionAndPublication);

    public PoolReplica? TryGetLocal(string poolId) => replicas.Value.TryGetLocal(poolId);

    public PoolReplica? Find(PoolReplicaId replicaId) => replicas.Value.Find(replicaId);

    public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) =>
        replicas.Value.WaitForLocalAsync(poolId, cancellationToken);

    public void Abandon(PoolReplicaId replicaId, string reason) => replicas.Value.Abandon(replicaId, reason);
}
