using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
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

internal sealed partial class ClusterPoolHomes(ILogger<ClusterPoolHomes> logger) : IPoolHomes
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, byte> failing = new(StringComparer.Ordinal);

    public async Task<HomeRoster> RosterAsync(ConnectedPool pool, CancellationToken cancellationToken)
    {
        try
        {
            var roster = new HomeRoster(await pool.Client.GetGrain<IHostRegistryGrain>(pool.PoolId).Replicas().WaitAsync(Deadline, cancellationToken).ConfigureAwait(false));
            if (failing.TryRemove(pool.PoolId, out _))
            {
                LogRecovered(logger, pool.PoolId);
            }

            return roster;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            if (failing.TryAdd(pool.PoolId, 0))
            {
                LogUnreadable(logger, pool.PoolId, exception.Message);
            }

            return HomeRoster.Unknown;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The registry of the pool {PoolId} cannot be read, so no instance is reloaded for a departed home until it can: {Reason}")]
    private static partial void LogUnreadable(ILogger logger, string poolId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The registry of the pool {PoolId} can be read again.")]
    private static partial void LogRecovered(ILogger logger, string poolId);
}
