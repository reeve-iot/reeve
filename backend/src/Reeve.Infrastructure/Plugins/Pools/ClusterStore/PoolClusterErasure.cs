using Orleans;
using Orleans.Runtime;
using Orleans.Runtime.MembershipService;
using Reeve.Infrastructure.Plugins.Pools.Clients;

namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public interface IPoolClusterErasure
{
    Task EraseAsync(string poolId, CancellationToken cancellationToken);
}

public sealed class PoolClusterErasure(PoolClusterStores stores, IPoolClientWithdrawal clients) : IPoolClusterErasure
{
    private const int MaxConflicts = 5;

    public async Task EraseAsync(string poolId, CancellationToken cancellationToken)
    {
        var scope = new PoolScope(poolId);
        var table = await stores.MembershipAsync(scope).ConfigureAwait(false);
        await MarkDeadAsync(poolId, table, cancellationToken).ConfigureAwait(false);
        await clients.WithdrawAsync(poolId, cancellationToken).ConfigureAwait(false);
        await table.DeleteMembershipTableEntries(scope.ClusterId).WaitAsync(cancellationToken).ConfigureAwait(false);
        await stores.PurgeStorageAsync(scope, cancellationToken).ConfigureAwait(false);
        stores.Evict(poolId);
    }

    private static async Task MarkDeadAsync(string poolId, AdoNetClusteringTable table, CancellationToken cancellationToken)
    {
        for (var conflicts = 0; conflicts < MaxConflicts;)
        {
            var rows = await table.ReadAllAsync(cancellationToken).ConfigureAwait(false);
            if (rows.Members.FirstOrDefault(row => row.Item1.Status != SiloStatus.Dead) is not { } alive)
            {
                return;
            }

            alive.Item1.Status = SiloStatus.Dead;
            if (!await table.UpdateRowAsync(alive.Item1, alive.Item2, rows.Version.Next(), cancellationToken).ConfigureAwait(false))
            {
                conflicts++;
            }
        }

        throw PoolRequestRefusals.PoolClusterBusy(poolId);
    }
}
