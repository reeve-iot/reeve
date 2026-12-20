using Reeve.Workloads.Abstractions;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Pools.Envelope;

internal sealed class PoolHostObservers(Func<IEnumerable<IPoolHostEndpoints>> endpointsOf, string backendReplicaId, TimeProvider clock, ILoggerFactory loggers) : IDisposable
{
    private readonly Lazy<IReadOnlyList<IPoolHostEndpoints>> endpoints = new(() => [.. endpointsOf()]);

    [SingleNodeState("The observers this process offers to the pools. A peer replica offers its own, and a restarted process builds them again when its pool clients connect.")]
    private readonly ConcurrentDictionary<string, PoolHostObserver> observers = new(StringComparer.Ordinal);

    public static PoolReplicaId IdOf(string backendReplicaId, string poolId) =>
        new(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(backendReplicaId + "|" + poolId))[..16]));

    public PoolHostObserver For(string poolId) =>
        observers.GetOrAdd(poolId, id => new PoolHostObserver(IdOf(backendReplicaId, id), endpoints.Value, clock, loggers.CreateLogger<PoolHostObserver>()));

    public string? PoolOf(PoolReplicaId replicaId) =>
        observers.FirstOrDefault(pair => pair.Value.ReplicaId == replicaId).Key;

    public bool Retire(string poolId)
    {
        var found = observers.TryRemove(poolId, out var gone);
        gone?.Dispose();
        return found;
    }

    public IReadOnlyList<string> Pools => [.. observers.Keys];

    public void Dispose()
    {
        foreach (var poolId in Pools)
        {
            Retire(poolId);
        }
    }
}
