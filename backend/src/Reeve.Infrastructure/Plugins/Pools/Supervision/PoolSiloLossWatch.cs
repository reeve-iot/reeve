using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Clients;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed partial class PoolSiloLossWatch(Func<IPoolGatewayLosses> losses, ILogger<PoolSiloLossWatch> logger) : IPoolMembershipWatch
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, IReadOnlyDictionary<SiloAddress, SiloStatus>> seen = new(StringComparer.Ordinal);

    private bool failing;

    public void Observed(string poolId, MembershipTableData table)
    {
        try
        {
            Record(poolId, table);
            lock (gate)
            {
                failing = false;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            bool first;
            lock (gate)
            {
                first = !failing;
                failing = true;
            }

            if (first)
            {
                LogNotWatched(logger, poolId, exception);
            }
        }
    }

    private void Record(string poolId, MembershipTableData table)
    {
        var current = GatewayLoss.StatusesOf(table);
        bool lost;
        lock (gate)
        {
            lost = seen.TryGetValue(poolId, out var previous) && GatewayLoss.Between(previous, current);
            seen[poolId] = current;
        }

        if (lost)
        {
            losses().Lost(poolId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The membership of the pool {PoolId} could not be checked for a lost silo; the backend's ensure every 30 s still starts the lost instances.")]
    private static partial void LogNotWatched(ILogger logger, string poolId, Exception exception);
}
