using Reeve.PluginHost.Grains;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed class PoolObservationOrder
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, ObservationStamp> applied = new(StringComparer.Ordinal);

    public bool Admits(string poolId, ObservationStamp stamp)
    {
        lock (gate)
        {
            if (applied.TryGetValue(poolId, out var last) && stamp.Precedes(last))
            {
                return false;
            }

            applied[poolId] = stamp;
            return true;
        }
    }

    public void Retain(IReadOnlySet<string> known)
    {
        lock (gate)
        {
            foreach (var gone in applied.Keys.Where(poolId => !known.Contains(poolId)).ToList())
            {
                applied.Remove(gone);
            }
        }
    }
}
