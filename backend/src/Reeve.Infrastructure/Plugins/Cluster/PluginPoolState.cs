using System.Collections.Frozen;
using System.Globalization;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed class PluginPoolState(FrozenDictionary<string, string> tokenHashes)
{
    public const string AggregateType = "plugin_pool";

    public IReadOnlyDictionary<string, string> TokenHashes => tokenHashes;

    public static PluginPoolState Build(IReadOnlyList<PluginPool> pools, PluginPoolState? previous)
    {
        var built = pools.ToFrozenDictionary(pool => pool.Id, pool => pool.TokenHash, StringComparer.Ordinal);
        return previous is not null && previous.Matches(built) ? previous : new PluginPoolState(built);
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"PluginPoolState({tokenHashes.Count} pools)");

    private bool Matches(FrozenDictionary<string, string> other) =>
        tokenHashes.Count == other.Count && tokenHashes.All(pair => other.TryGetValue(pair.Key, out var hash) && hash == pair.Value);
}
