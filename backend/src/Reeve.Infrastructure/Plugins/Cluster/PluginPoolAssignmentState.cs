using System.Collections.Frozen;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed class PluginPoolAssignmentState(FrozenDictionary<string, string> pools)
{
    public const string AggregateType = "plugin_pool_assignment";

    public static string Fold(string pluginTypeId) => pluginTypeId.Trim().ToLowerInvariant();

    public string? TryPoolOf(string pluginTypeId) => pools.GetValueOrDefault(Fold(pluginTypeId));

    public static PluginPoolAssignmentState Build(IReadOnlyList<PluginPoolAssignment> assignments, PluginPoolAssignmentState? previous)
    {
        var built = assignments.ToFrozenDictionary(assignment => Fold(assignment.PluginTypeId), assignment => assignment.PoolId, StringComparer.Ordinal);
        return previous is not null && previous.Matches(built) ? previous : new PluginPoolAssignmentState(built);
    }

    private bool Matches(FrozenDictionary<string, string> other) =>
        pools.Count == other.Count && pools.All(pair => other.TryGetValue(pair.Key, out var poolId) && poolId == pair.Value);
}
