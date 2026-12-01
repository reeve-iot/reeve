namespace Reeve.Infrastructure.Plugins.Pools;

public readonly record struct PoolReplicaId(Guid Value)
{
    public static PoolReplicaId New() => new(Guid.NewGuid());
}
