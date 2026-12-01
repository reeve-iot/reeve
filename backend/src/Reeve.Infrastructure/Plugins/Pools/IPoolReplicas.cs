namespace Reeve.Infrastructure.Plugins.Pools;

public interface IPoolReplicas
{
    PoolReplica? TryGetLocal(string poolId);

    Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken);
}
