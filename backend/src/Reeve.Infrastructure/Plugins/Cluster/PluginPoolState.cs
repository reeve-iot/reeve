using System.Collections.Frozen;
using System.Globalization;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed class PluginPoolState(FrozenDictionary<string, string> tokenHashes, FrozenDictionary<string, string> tokenOwners)
{
    public IReadOnlyDictionary<string, string> TokenHashes => tokenHashes;

    public string? OwnerOf(string tokenHash) => tokenOwners.GetValueOrDefault(tokenHash);

    public static PluginPoolState Build(IReadOnlyList<PluginPool> pools, PluginPoolState? previous)
    {
        var built = pools.ToFrozenDictionary(pool => pool.Id, pool => pool.TokenHash, StringComparer.Ordinal);
        if (previous is not null && previous.Matches(built))
        {
            return previous;
        }

        var owners = pools.Where(pool => pool.ApplicationId is not null)
            .ToFrozenDictionary(pool => pool.TokenHash, pool => pool.Id, StringComparer.Ordinal);
        return new PluginPoolState(built, owners);
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"PluginPoolState({tokenHashes.Count} pools)");

    private bool Matches(FrozenDictionary<string, string> other) =>
        tokenHashes.Count == other.Count && tokenHashes.All(pair => other.TryGetValue(pair.Key, out var hash) && hash == pair.Value);
}
