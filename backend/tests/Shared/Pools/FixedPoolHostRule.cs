using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Tests.Shared;

internal sealed class FixedPoolHostRule : IPoolHostRule
{
    private readonly ConcurrentDictionary<string, byte> hostedElsewhere = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> singleCopyHere = new(StringComparer.Ordinal);
    private IPoolAssignments? placedBy;
    private readonly ConcurrentDictionary<string, string> placements = new(StringComparer.OrdinalIgnoreCase);

    public static FixedPoolHostRule Never() => new();

    public FixedPoolHostRule HostedElsewhere(params string[] poolIds)
    {
        foreach (var poolId in poolIds)
        {
            hostedElsewhere[poolId] = 0;
        }

        return this;
    }

    public FixedPoolHostRule SingleCopyHeldHere(params string[] poolIds)
    {
        foreach (var poolId in poolIds)
        {
            singleCopyHere[poolId] = 0;
        }

        return this;
    }

    public FixedPoolHostRule Placing(string pluginTypeId, string poolId)
    {
        placements[pluginTypeId] = poolId;
        return this;
    }

    public FixedPoolHostRule PlacedBy(IPoolAssignments assignments)
    {
        placedBy = assignments;
        return this;
    }

    public void HostedHere(string poolId) => hostedElsewhere.TryRemove(poolId, out _);

    public bool SingleCopy(string poolId) => singleCopyHere.ContainsKey(poolId);

    public bool Holds(string poolId) => hostedElsewhere.ContainsKey(poolId);

    public string? PoolOf(string pluginTypeId) => placements.GetValueOrDefault(pluginTypeId) ?? placedBy?.PoolOf(pluginTypeId);
}
