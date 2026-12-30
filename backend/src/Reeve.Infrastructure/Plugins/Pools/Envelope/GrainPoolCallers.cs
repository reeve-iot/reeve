using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools.Envelope;

internal sealed class GrainPoolCallers(IPoolClients clients, PooledBindings bindings, string process, TimeProvider clock, Func<Orleans.IGrainFactory, IPoolGrains>? grainsOf = null, Func<Orleans.IGrainFactory, IPoolScopeGrains>? scopesOf = null) : IDisposable
{
    private readonly ConcurrentDictionary<string, GrainPoolCaller> callers = new(StringComparer.Ordinal);

    public GrainPoolCaller For(string poolId) =>
        callers.GetOrAdd(poolId, id => new GrainPoolCaller(id, clients, bindings, process, clock, grainsOf, scopesOf));

    public void Dispose()
    {
        foreach (var caller in callers.Values)
        {
            caller.Dispose();
        }
    }
}
