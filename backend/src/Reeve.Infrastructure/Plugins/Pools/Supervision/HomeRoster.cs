using Orleans;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed record HomeRoster(IReadOnlyList<string>? Live)
{
    public static readonly HomeRoster Unknown = new((IReadOnlyList<string>?)null);

    public bool HasLeft(string home) => Live is not null && !Live.Contains(home, StringComparer.Ordinal);

    public bool Acts(string replicaId) => Live is [var first, ..] && string.Equals(first, replicaId, StringComparison.Ordinal);
}

internal interface IPoolHomes
{
    Task<HomeRoster> RosterAsync(ConnectedPool pool, CancellationToken cancellationToken);
}

internal sealed class ClusterPoolHomes : IPoolHomes
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    public async Task<HomeRoster> RosterAsync(ConnectedPool pool, CancellationToken cancellationToken)
    {
        try
        {
            return new HomeRoster(await pool.Client.GetGrain<IHostRegistryGrain>(pool.PoolId).Replicas().WaitAsync(Deadline, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            return HomeRoster.Unknown;
        }
    }
}
