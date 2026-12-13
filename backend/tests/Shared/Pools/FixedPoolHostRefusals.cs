using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Tests.Shared;

internal sealed class FixedPoolHostRefusals : IPoolHostRefusals
{
    private readonly ConcurrentDictionary<Guid, PoolHostRefusal> instances = new();
    private PoolHostRefusal? everyInstance;
    private readonly ConcurrentDictionary<string, PoolHostRefusal> types = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PoolHostRefusal> pools = new(StringComparer.Ordinal);

    public static FixedPoolHostRefusals Never() => new();

    public FixedPoolHostRefusals RefusingInstance(Guid instanceId, string message)
    {
        instances[instanceId] = new PoolHostRefusal(message);
        return this;
    }

    public FixedPoolHostRefusals RefusingInstanceHostedBy(Guid instanceId, string message)
    {
        instances[instanceId] = new PoolHostRefusal(message, NamesOtherHost: true);
        return this;
    }

    public FixedPoolHostRefusals RefusingEveryInstance(string message)
    {
        Volatile.Write(ref everyInstance, new PoolHostRefusal(message));
        return this;
    }

    public FixedPoolHostRefusals RefusingType(string pluginTypeId, string message)
    {
        types[pluginTypeId] = new PoolHostRefusal(message);
        return this;
    }

    public FixedPoolHostRefusals RefusingPool(string poolId, string message)
    {
        pools[poolId] = new PoolHostRefusal(message);
        return this;
    }

    public FixedPoolHostRefusals RefusingPoolHostedBy(string poolId, string message)
    {
        pools[poolId] = new PoolHostRefusal(message, NamesOtherHost: true);
        return this;
    }

    public Task<PoolHostRefusal?> ForInstanceAsync(Guid instanceId, string? pluginTypeId, CancellationToken cancellationToken) =>
        Task.FromResult(instances.GetValueOrDefault(instanceId) ?? Volatile.Read(ref everyInstance));

    public Task<PoolHostRefusal?> ForTypeAsync(string pluginTypeId, CancellationToken cancellationToken) =>
        Task.FromResult(types.GetValueOrDefault(pluginTypeId));

    public Task<PoolHostRefusal?> ForPooledTypeAsync(string pluginTypeId, string poolId, CancellationToken cancellationToken) =>
        Task.FromResult(pools.GetValueOrDefault(poolId));

    public Task<PoolHostRefusal?> ForAssignmentAsync(string pluginTypeId, string poolId, CancellationToken cancellationToken) =>
        Task.FromResult(pools.GetValueOrDefault(poolId));
}
