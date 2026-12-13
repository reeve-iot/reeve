using System.Collections.Frozen;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed class PluginPoolAssignmentState(FrozenDictionary<string, string> pools)
{
    public const string AggregateType = "plugin_pool_assignment";

    internal FrozenDictionary<string, string> Pools => pools;

    public string? TryPoolOf(string pluginTypeId) => pools.GetValueOrDefault(PluginGrantState.Fold(pluginTypeId));

    public IReadOnlySet<string> PlacedSince(PluginPoolAssignmentState? previous) =>
        previous is null
            ? FrozenSet<string>.Empty
            : pools.Keys.Where(typeId => !previous.Pools.ContainsKey(typeId)).ToFrozenSet(StringComparer.Ordinal);

    public static PluginPoolAssignmentState Build(IReadOnlyList<PluginPoolAssignment> assignments, PluginPoolAssignmentState? previous)
    {
        var built = assignments.ToFrozenDictionary(assignment => PluginGrantState.Fold(assignment.PluginTypeId), assignment => assignment.PoolId, StringComparer.Ordinal);
        return previous is not null && previous.Matches(built) ? previous : new PluginPoolAssignmentState(built);
    }

    private bool Matches(FrozenDictionary<string, string> other) =>
        pools.Count == other.Count && pools.All(pair => other.TryGetValue(pair.Key, out var poolId) && poolId == pair.Value);
}
