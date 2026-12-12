using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Tests.Shared;

internal sealed class FixedPoolHostRule : IPoolHostRule
{
    private readonly ConcurrentDictionary<string, byte> hostedElsewhere = new(StringComparer.Ordinal);

    public static FixedPoolHostRule Never() => new();

    public FixedPoolHostRule HostedElsewhere(params string[] poolIds)
    {
        foreach (var poolId in poolIds)
        {
            hostedElsewhere[poolId] = 0;
        }

        return this;
    }

    public void HostedHere(string poolId) => hostedElsewhere.TryRemove(poolId, out _);

    public bool Holds(string poolId) => hostedElsewhere.ContainsKey(poolId);
}
