using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Repositories;

internal sealed class IndexWithdrawals
{
    private const string WidgetResourceType = "widget";
    private const string BlueprintResourceType = "blueprint";

    private readonly IReadOnlyDictionary<Guid, string?> indexHosts;
    private readonly ILookup<(Guid IndexId, string ResourceType), ResourceIndexEntry> entries;

    private IndexWithdrawals(IReadOnlyDictionary<Guid, string?> indexHosts, IReadOnlyCollection<ResourceIndexEntry> entries)
    {
        this.indexHosts = indexHosts;
        this.entries = entries.ToLookup(e => (e.IndexId, e.ResourceType));
    }

    public static async Task<IndexWithdrawals> LoadAsync(
        ReeveDbContext db, IEnumerable<Guid?> ownerIndexIds, CancellationToken cancellationToken)
    {
        var ids = ownerIndexIds.OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
            return new IndexWithdrawals(new Dictionary<Guid, string?>(), []);

        var urls = await db.ResourceIndexes.AsNoTracking()
            .Where(i => ids.Contains(i.Id))
            .Select(i => new { i.Id, i.Url })
            .ToListAsync(cancellationToken);
        var entries = await db.ResourceIndexEntries.AsNoTracking()
            .Where(e => ids.Contains(e.IndexId)
                && (e.ResourceType == WidgetResourceType || e.ResourceType == BlueprintResourceType))
            .ToListAsync(cancellationToken);

        return new IndexWithdrawals(
            urls.ToDictionary(i => i.Id, i => ResourceIndexMaterializationService.TryGetHost(i.Url)), entries);
    }

    public IndexListing Of(WidgetRepository repository)
    {
        if (repository.OwnerIndexId is not Guid indexId)
            return IndexListing.None;

        var host = indexHosts.GetValueOrDefault(indexId);
        return IndexListing.From(indexId, entries[(indexId, WidgetResourceType)].Where(entry =>
            ResourceIndexMaterializationService.TryMapWidget(entry, host, out var url, out _, out _, out _)
                ? SameAddress(url, repository.Url)
                : !repository.OwnerIndexAdopted && string.Equals(entry.ResourceId, repository.Name, StringComparison.Ordinal)));
    }

    public IndexListing Of(BlueprintRepository repository, string blueprintId)
    {
        if (repository.OwnerIndexId is not Guid indexId)
            return IndexListing.None;

        var host = indexHosts.GetValueOrDefault(indexId);
        return IndexListing.From(indexId, entries[(indexId, BlueprintResourceType)]
            .Where(entry => string.Equals(entry.ResourceId, blueprintId, StringComparison.Ordinal))
            .Where(entry => ResourceIndexMaterializationService.BuildBlueprintRepoUrl(entry, host) is { } url
                ? SameAddress(url, repository.Url)
                : !repository.OwnerIndexAdopted));
    }

    private static bool SameAddress(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

internal sealed class IndexListing
{
    public static readonly IndexListing None = new(null, false, new HashSet<string>(StringComparer.Ordinal));

    private readonly Guid? indexId;
    private readonly bool allVersions;
    private readonly IReadOnlySet<string> versions;

    private IndexListing(Guid? indexId, bool allVersions, IReadOnlySet<string> versions)
    {
        this.indexId = indexId;
        this.allVersions = allVersions;
        this.versions = versions;
    }

    public static IndexListing From(Guid indexId, IEnumerable<ResourceIndexEntry> matching)
    {
        var listed = matching.ToList();
        if (listed.Count == 0)
            return None;

        var withdrawn = listed.Where(e => e.Yanked).ToList();
        return new IndexListing(
            indexId,
            withdrawn.Any(e => string.IsNullOrWhiteSpace(e.Version)),
            withdrawn.Where(e => !string.IsNullOrWhiteSpace(e.Version))
                .Select(e => Canonical(e.Version!))
                .ToHashSet(StringComparer.Ordinal));
    }

    public bool IsWithdrawn(string? version) =>
        version is not null && (allVersions || versions.Contains(Canonical(version)));

    public bool OffersUpdate(string? installedVersion, string offeredVersion) =>
        installedVersion is not null && installedVersion != offeredVersion && !IsWithdrawn(offeredVersion);

    public string Origin(IReadOnlyDictionary<Guid, string> enabledIndexNames) =>
        indexId is Guid id && enabledIndexNames.TryGetValue(id, out var name) ? $"index:{name}" : "standalone";

    private static string Canonical(string version) => version.Trim().TrimStart('v', 'V');
}
