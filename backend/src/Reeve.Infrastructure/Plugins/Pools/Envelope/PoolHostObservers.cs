using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Pools.Envelope;

internal sealed class PoolHostObservers(Func<IEnumerable<IPoolHostEndpoints>> endpointsOf, TimeProvider clock, ILoggerFactory loggers) : IDisposable
{
    private readonly Lazy<IReadOnlyList<IPoolHostEndpoints>> endpoints = new(() => [.. endpointsOf()]);
    private readonly ConcurrentDictionary<string, PoolHostObserver> observers = new(StringComparer.Ordinal);

    public PoolHostObserver For(string poolId) =>
        observers.GetOrAdd(poolId, _ => new PoolHostObserver(PoolReplicaId.New(), endpoints.Value, clock, loggers.CreateLogger<PoolHostObserver>()));

    public void Retain(IReadOnlySet<string> poolIds)
    {
        foreach (var poolId in observers.Keys.Where(poolId => !poolIds.Contains(poolId)))
        {
            if (observers.TryRemove(poolId, out var gone))
            {
                gone.Dispose();
            }
        }
    }

    public void Dispose() => Retain(new HashSet<string>());
}
