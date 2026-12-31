using Microsoft.EntityFrameworkCore;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Repositories;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Repositories;

public static class MarketplaceIndexPrecedence
{
    public readonly record struct Resolution(string Origin, bool Yanked)
    {
        public bool FromIndex => Origin.StartsWith("index:", StringComparison.Ordinal);
    }

    public static IReadOnlyDictionary<Guid, string> EnabledNames(IFeatureConfig<IndexesConfig> indexes) =>
        Enabled(indexes).ToDictionary(i => i.Id, i => i.Name);

    private static IEnumerable<IndexConfig> Enabled(IFeatureConfig<IndexesConfig> indexes) =>
        (indexes.TryGet() ?? throw new ConfigurationNotLoadedException(nameof(ConfigGroup.Indexes))).Indexes
            .Where(i => i.Enabled);

    public static async Task<IReadOnlyDictionary<string, Resolution>> ResolveAsync(
        ReeveDbContext db,
        IFeatureConfig<IndexesConfig> indexes,
        string resourceType,
        IEnumerable<(string Id, string? Version)> standalone,
        CancellationToken cancellationToken)
    {
        var type = resourceType.Trim().ToLowerInvariant();

        var standaloneList = standalone.ToList();
        var ids = standaloneList.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);

        var enabled = Enabled(indexes).ToDictionary(i => i.Id);
        var enabledIds = enabled.Keys.ToList();

        var entries = await db.ResourceIndexEntries.AsNoTracking()
            .Where(e => e.ResourceType == type && ids.Contains(e.ResourceId) && enabledIds.Contains(e.IndexId))
            .Select(e => new { e.ResourceId, e.Version, e.Yanked, e.IndexId })
            .ToListAsync(cancellationToken);
        var indexed = entries.Select(e => new { e.ResourceId, e.Version, e.Yanked, enabled[e.IndexId].Name, enabled[e.IndexId].Priority });

        var standaloneResources = standaloneList
            .Select(s => new StandaloneResource(ResourceIdentity.Of(type, s.Id), s.Version));
        var indexedResources = indexed
            .Select(x => new IndexedResource(ResourceIdentity.Of(type, x.ResourceId), x.Name, x.Priority, x.Version, x.Yanked));

        var resolved = ResourcePrecedenceResolver.Resolve(standaloneResources, indexedResources);

        return resolved.ToDictionary(r => r.Identity.Id, r => new Resolution(r.Origin, r.Yanked));
    }
}
