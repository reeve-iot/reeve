using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools.Envelope;

internal sealed class GrainPoolCallers(IPoolClients clients, PooledBindings bindings, TimeProvider clock, Func<Orleans.IGrainFactory, IPoolGrains>? grainsOf = null, Func<Orleans.IGrainFactory, IPoolScopeGrains>? scopesOf = null)
{
    private readonly ConcurrentDictionary<string, GrainPoolCaller> callers = new(StringComparer.Ordinal);

    public GrainPoolCaller For(string poolId) =>
        callers.GetOrAdd(poolId, id => new GrainPoolCaller(id, clients, bindings, clock, grainsOf, scopesOf));
}
