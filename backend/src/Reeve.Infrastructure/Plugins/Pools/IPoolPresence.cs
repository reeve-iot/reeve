namespace Reeve.Infrastructure.Plugins.Pools;

public sealed record PoolPresence(PoolReplica? Replica, DateTimeOffset Since, bool EverPublished);

public interface IPoolPresence
{
    PoolPresence Of(string poolId);

    IReadOnlyList<PoolPresence> Live();
}
