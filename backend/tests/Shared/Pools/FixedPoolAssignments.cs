using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Tests.Shared;

internal sealed class FixedPoolAssignments : IPoolAssignments
{
    private readonly ConcurrentDictionary<string, string> assigned = new(StringComparer.Ordinal);

    public string PoolOf(string pluginTypeId) =>
        assigned.TryGetValue(Fold(pluginTypeId), out var poolId) ? poolId : PoolIds.Default;

    public void Assign(string pluginTypeId, string poolId) => assigned[Fold(pluginTypeId)] = poolId;

    private static string Fold(string pluginTypeId) => pluginTypeId.Trim().ToLowerInvariant();
}
