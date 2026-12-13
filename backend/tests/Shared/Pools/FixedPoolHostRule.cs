using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Tests.Shared;

internal sealed class FixedPoolHostRule : IPoolHostRule
{
    private readonly ConcurrentDictionary<string, byte> hostedElsewhere = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> singleCopyHere = new(StringComparer.Ordinal);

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

    public void HostedHere(string poolId) => hostedElsewhere.TryRemove(poolId, out _);

    public bool SingleCopy(string poolId) => hostedElsewhere.ContainsKey(poolId) || singleCopyHere.ContainsKey(poolId);

    public bool Holds(string poolId) => hostedElsewhere.ContainsKey(poolId);
}
