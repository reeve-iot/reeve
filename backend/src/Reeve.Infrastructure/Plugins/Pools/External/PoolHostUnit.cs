using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.External;

internal sealed partial class PoolHostUnit(IPoolReplicas replicas, ILogger<PoolHostUnit> logger) : IOwnedUnit
{
    public const string Kind = Reeve.Application.Abstractions.PoolHostKey.Kind;

    [SingleNodeState("The host keys this process holds a tenure of. The key's owner is its row in reeve_cluster.owned; a restarted process holds none and creates them again for the pools it hosts.")]
    private readonly Dictionary<string, OwnedContext> tenures = new(StringComparer.Ordinal);

    private readonly Lock gate = new();

    internal bool Holds(string poolId)
    {
        lock (gate)
        {
            return tenures.ContainsKey(poolId);
        }
    }

    internal IReadOnlyList<OwnedContext> Tenures
    {
        get
        {
            lock (gate)
            {
                return [.. tenures.Values];
            }
        }
    }

    public async Task OnAcquiredAsync(OwnedContext context, CancellationToken stop)
    {
        if (replicas.TryGetLocal(context.Key) is null)
        {
            LogEndedUnhosted(logger, context.Key);
            try
            {
                await context.EndAsync(stop).ConfigureAwait(false);
            }
            catch (OwnershipLostException)
            {
            }

            return;
        }

        lock (gate)
        {
            if (stop.IsCancellationRequested)
            {
                return;
            }

            tenures[context.Key] = context;
        }

        LogHeld(logger, context.Key, context.Token);
    }

    public Task OnLostAsync(OwnedContext context)
    {
        bool removed;
        lock (gate)
        {
            removed = tenures.TryGetValue(context.Key, out var held) && ReferenceEquals(held, context) && tenures.Remove(context.Key);
        }

        if (removed)
        {
            LogLost(logger, context.Key, context.Token);
        }

        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId}: this replica holds the pool's host key (tenure {Token}).")]
    private static partial void LogHeld(ILogger logger, string poolId, long token);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId}: the host key's tenure {Token} ended on this replica.")]
    private static partial void LogLost(ILogger logger, string poolId, long token);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pool {PoolId}: the host key started here after the pool's session ended, so it is ended.")]
    private static partial void LogEndedUnhosted(ILogger logger, string poolId);
}
