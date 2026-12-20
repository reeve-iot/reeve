using Orleans.Configuration;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Clients;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal interface IPoolSiloLiveness
{
    Task<bool> AnySiloAliveAsync(string poolId, CancellationToken cancellationToken);
}

internal sealed class PoolSiloLiveness(Func<IPoolMembership> membership, TimeProvider clock) : IPoolSiloLiveness
{
    public static readonly TimeSpan FreshnessBound = new ClusterMembershipOptions().IAmAliveTablePublishTimeout * new ClusterMembershipOptions().NumMissedTableIAmAliveLimit;

    public async Task<bool> AnySiloAliveAsync(string poolId, CancellationToken cancellationToken)
    {
        try
        {
            var table = await membership().ReadAllAsync(poolId, cancellationToken).ConfigureAwait(false);
            var now = clock.GetUtcNow().UtcDateTime;
            return table.Members.Any(member => member.Item1.Status == SiloStatus.Active && now - Latest(member.Item1) <= FreshnessBound);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return true;
        }
    }

    private static DateTime Latest(MembershipEntry entry) => entry.IAmAliveTime > entry.StartTime ? entry.IAmAliveTime : entry.StartTime;
}
