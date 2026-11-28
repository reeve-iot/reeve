namespace Reeve.Application.Repositories;

public sealed record ResourceIdentity(string Type, string Id)
{
    public static ResourceIdentity Of(string type, string id) =>
        new(type.Trim().ToLowerInvariant(), id.Trim());
}

public sealed record StandaloneResource(ResourceIdentity Identity, string? Version);

public sealed record IndexedResource(ResourceIdentity Identity, string IndexName, int Priority, string? Version, bool Yanked);

public sealed record ResolvedResource(ResourceIdentity Identity, string Origin, string? Version, bool Yanked);

public static class ResourcePrecedenceResolver
{
    public static IReadOnlyList<ResolvedResource> Resolve(
        IEnumerable<StandaloneResource> standalone,
        IEnumerable<IndexedResource> indexed)
    {
        var result = new Dictionary<ResourceIdentity, ResolvedResource>();

        foreach (var s in standalone)
            result[s.Identity] = new ResolvedResource(s.Identity, "standalone", s.Version, Yanked: false);

        foreach (var group in indexed.GroupBy(i => i.Identity))
        {
            var winner = group
                .OrderByDescending(i => i.Priority)
                .ThenBy(i => i.IndexName, StringComparer.OrdinalIgnoreCase)
                .First();

            result[group.Key] = new ResolvedResource(
                winner.Identity, $"index:{winner.IndexName}", winner.Version, winner.Yanked);
        }

        return result.Values.ToArray();
    }
}
