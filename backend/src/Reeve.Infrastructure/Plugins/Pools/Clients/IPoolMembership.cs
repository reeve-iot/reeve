using Orleans;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public interface IPoolMembership
{
    Task<MembershipTableData> ReadAllAsync(string poolId, CancellationToken cancellationToken);
}

public sealed class StoredPoolMembership(PoolClusterStores stores) : IPoolMembership
{
    public async Task<MembershipTableData> ReadAllAsync(string poolId, CancellationToken cancellationToken)
    {
        var table = await stores.MembershipAsync(new PoolScope(poolId)).ConfigureAwait(false);
        return await table.ReadAllOrEmptyAsync(cancellationToken).ConfigureAwait(false);
    }
}
