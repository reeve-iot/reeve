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
            return table.Members.Any(member => IsAlive(member.Item1, now) || IsLeaving(member.Item1, now));
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return true;
        }
    }

    public static bool IsAlive(MembershipEntry entry, DateTime now) =>
        entry.Status == SiloStatus.Active && IsFresh(entry, now);

    private static bool IsLeaving(MembershipEntry entry, DateTime now) =>
        entry.Status is SiloStatus.ShuttingDown or SiloStatus.Stopping && IsFresh(entry, now);

    private static bool IsFresh(MembershipEntry entry, DateTime now) => now - Latest(entry) <= FreshnessBound;

    private static DateTime Latest(MembershipEntry entry) => entry.IAmAliveTime > entry.StartTime ? entry.IAmAliveTime : entry.StartTime;
}
