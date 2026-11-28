using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Repositories;

internal sealed class PluginIndexYanks
{
    public const string ResourceType = "plugin";

    public static readonly PluginIndexYanks None = new(null, null, false, Empty(), Empty());

    private readonly Guid? indexId;
    private readonly bool allVersions;
    private readonly IReadOnlySet<string> yanked;
    private readonly IReadOnlySet<string> listed;

    private PluginIndexYanks(Guid? indexId, string? resourceId, bool allVersions, IReadOnlySet<string> yanked, IReadOnlySet<string> listed)
    {
        this.indexId = indexId;
        ResourceId = resourceId;
        this.allVersions = allVersions;
        this.yanked = yanked;
        this.listed = listed;
    }

    public string? ResourceId { get; }

    public bool IsYanked(string version) => allVersions || yanked.Contains(Canonical(version));

    public bool ListsUnyanked(string version) => !IsYanked(version) && listed.Contains(Canonical(version));

    public IndexYankMark? MarkFor(string version, IndexYankMark? previous)
    {
        if (indexId is not Guid owner)
            return null;
        if (IsYanked(version))
            return new IndexYankMark(owner, allVersions);
        if (previous is not { } kept || kept.IndexId != owner || (kept.AllVersions && !allVersions))
            return null;
        return ListsUnyanked(version) ? null : kept;
    }

    public static async Task<PluginIndexYanks> ForRepositoryAsync(ReeveDbContext db, PluginRepository repo, CancellationToken cancellationToken)
        => (await ForRepositoriesAsync(db, [repo], cancellationToken)).GetValueOrDefault(repo.Id, None);

    public static async Task<IReadOnlyDictionary<Guid, PluginIndexYanks>> ForRepositoriesAsync(
        ReeveDbContext db, IReadOnlyCollection<PluginRepository> repos, CancellationToken cancellationToken)
    {
        var indexIds = repos.Where(r => r.OwnerIndexId is not null).Select(r => r.OwnerIndexId!.Value).Distinct().ToList();
        if (indexIds.Count == 0)
            return new Dictionary<Guid, PluginIndexYanks>();

        var entries = await db.ResourceIndexEntries.AsNoTracking()
            .Where(e => indexIds.Contains(e.IndexId) && e.ResourceType == ResourceType)
            .ToListAsync(cancellationToken);
        var byIndex = entries.ToLookup(e => e.IndexId);

        var result = new Dictionary<Guid, PluginIndexYanks>();
        foreach (var repo in repos)
        {
            if (repo.OwnerIndexId is Guid indexId && From(indexId, repo, byIndex[indexId].ToList()) is { } yanks)
                result[repo.Id] = yanks;
        }
        return result;
    }

    public static bool HoldsYankedEntry(PluginRepository repo, IReadOnlySet<string> yankedResourceIds) =>
        !repo.OwnerIndexAdopted && yankedResourceIds.Contains(repo.DisplayName);

    private static PluginIndexYanks? From(Guid indexId, PluginRepository repo, IReadOnlyCollection<ResourceIndexEntry> entries)
    {
        if (ResourceIdOf(repo, entries) is not { } resourceId)
            return null;

        var own = entries.Where(e => string.Equals(e.ResourceId, resourceId, StringComparison.Ordinal)).ToList();
        var yankedEntries = own.Where(e => e.Yanked).ToList();
        return new PluginIndexYanks(
            indexId,
            resourceId,
            yankedEntries.Any(e => string.IsNullOrWhiteSpace(e.Version)),
            Versions(yankedEntries),
            Versions(own.Where(e => !e.Yanked)));
    }

    private static string? ResourceIdOf(PluginRepository repo, IReadOnlyCollection<ResourceIndexEntry> entries)
    {
        var mapped = entries.FirstOrDefault(e =>
            ResourceIndexMaterializationService.TryMapPlugin(e, out var slug, out _, out _, out _)
            && string.Equals(slug, repo.Slug, StringComparison.OrdinalIgnoreCase));
        if (mapped is not null)
            return mapped.ResourceId;
        if (repo.OwnerIndexAdopted)
            return null;
        return entries.FirstOrDefault(e => string.Equals(e.ResourceId, repo.DisplayName, StringComparison.Ordinal))?.ResourceId;
    }

    private static IReadOnlySet<string> Versions(IEnumerable<ResourceIndexEntry> entries) =>
        entries.Where(e => !string.IsNullOrWhiteSpace(e.Version)).Select(e => Canonical(e.Version!)).ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> Empty() => new(StringComparer.Ordinal);

    private static string Canonical(string version) => version.Trim().TrimStart('v', 'V');
}

internal readonly record struct IndexYankMark(Guid IndexId, bool AllVersions);
