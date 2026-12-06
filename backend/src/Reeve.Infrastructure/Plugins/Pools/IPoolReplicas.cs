namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPoolReplicas
{
    PoolReplica? TryGetLocal(string poolId);

    PoolReplica? Find(PoolReplicaId replicaId);

    Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken);

    void Abandon(PoolReplicaId replicaId, string reason);
}
