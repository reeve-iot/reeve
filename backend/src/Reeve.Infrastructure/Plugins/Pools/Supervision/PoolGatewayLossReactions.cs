using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Envelope;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal interface IPoolGatewayLosses
{
    void Lost(string poolId);
}

internal sealed partial class PoolGatewayLossReactions(IPoolReregistrations registrations, IPooledInstances instances, ILogger<PoolGatewayLossReactions> logger) : IPoolGatewayLosses
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, PoolRoundPhase> phases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> rounds = new(StringComparer.Ordinal);

    public void Lost(string poolId)
    {
        lock (gate)
        {
            var (next, startNow) = phases.GetValueOrDefault(poolId, new PoolRoundPhase.Idle()).Requested();
            phases[poolId] = next;
            if (startNow)
            {
                rounds[poolId] = Task.Run(() => RoundsAsync(poolId), CancellationToken.None);
            }
        }
    }

    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task[] pending;
            lock (gate)
            {
                pending = [.. rounds.Values.Where(round => !round.IsCompleted)];
            }

            if (pending.Length == 0)
            {
                return;
            }

            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }

    private async Task RoundsAsync(string poolId)
    {
        var again = true;
        while (again)
        {
            try
            {
                await RegisterAsync(poolId).ConfigureAwait(false);
                instances.Ensure();
            }
            finally
            {
                lock (gate)
                {
                    var (next, runAgain) = phases[poolId].Finished();
                    phases[poolId] = next;
                    again = runAgain;
                }
            }
        }
    }

    private async Task RegisterAsync(string poolId)
    {
        try
        {
            if (!await registrations.ReregisterAsync(poolId, CancellationToken.None).ConfigureAwait(false))
            {
                LogNotRegistered(logger, poolId, null);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogNotRegistered(logger, poolId, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "After a silo of the pool {PoolId} died, this replica could not register its host observer again; the next round of registrations tries again.")]
    private static partial void LogNotRegistered(ILogger logger, string poolId, Exception? exception);
}
