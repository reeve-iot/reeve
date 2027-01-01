using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Application.Configuration;
using Reeve.Application.Common;
using Reeve.Application.Versioning;
using Reeve.Application.Widgets;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Widgets;

internal sealed class WidgetGalleryService(
    ReeveDbContext db,
    IOptions<WidgetGalleryOptions> options,
    IObjectStorageProvider objectStorageProvider,
    IAppVersionProvider appVersion,
    IFeatureConfig<IndexesConfig> indexes,
    IHostRuntimeVersion host) : IWidgetGalleryService
{
    private const string Compatible = "compatible";
    private const string NeedsUpdate = "needs-update";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private IObjectStorage WidgetStorage => objectStorageProvider.ForCore("widgets");

    public async Task<WidgetGalleryPageDto> ListAsync(WidgetGalleryFilterDto filter, CancellationToken cancellationToken = default)
    {
        var query = db.WidgetCacheEntries
            .AsNoTracking()
            .Include(e => e.Repository)
            .Where(e => e.Repository.Enabled)
            .AsQueryable();

        if (filter.RepositoryId.HasValue)
            query = query.Where(e => e.RepositoryId == filter.RepositoryId.Value);

        var entries = await query.ToListAsync(cancellationToken);

        var allInstallKeys = await db.WidgetInstallations
            .AsNoTracking()
            .Select(i => new { i.RepositoryId, i.WidgetId })
            .ToListAsync(cancellationToken);

        var aggregator = WidgetInstallationCountAggregator.From(
            allInstallKeys.Select(i => (i.RepositoryId, i.WidgetId)));

        var withdrawals = await IndexWithdrawals.LoadAsync(db, entries.Select(e => e.Repository.OwnerIndexId), cancellationToken);
        var indexNames = MarketplaceIndexPrecedence.EnabledNames(indexes);
        var result = new List<WidgetGalleryItemDto>();

        foreach (var entry in entries)
        {
            var manifestEntry = await ReadManifestEntryAsync(entry, cancellationToken);
            if (manifestEntry == null)
                continue;

            var contentJson = await ReadBlobAsync(entry.ContentKey, cancellationToken);
            var extendedManifest = contentJson != null ? ParseExtended(contentJson) : null;
            var sdk = WidgetSdkCompatibility.Judge(contentJson, manifestEntry.Name, host);
            var category = extendedManifest?.Category;
            var screenshotUrl = extendedManifest?.Screenshots?.FirstOrDefault();

            if (!MatchesCategory(filter, manifestEntry, category) || !MatchesSearch(filter, manifestEntry))
                continue;

            var latestInstall = await db.WidgetInstallations
                .AsNoTracking()
                .Where(i => i.RepositoryId == entry.RepositoryId && i.WidgetId == entry.WidgetId)
                .OrderByDescending(i => i.InstalledUtc)
                .FirstOrDefaultAsync(cancellationToken);

            var installedVersion = latestInstall?.InstalledVersion;

            if (!MatchesCompatibility(filter, extendedManifest, sdk))
                continue;

            var installCount = aggregator.GetCount(entry.RepositoryId, entry.WidgetId);

            var listing = withdrawals.Of(entry.Repository);
            var updateAvailable = Admits(sdk) && listing.OffersUpdate(installedVersion, entry.Version);
            result.Add(BuildItem(entry, manifestEntry, installedVersion, updateAvailable, category, screenshotUrl, installCount) with
            {
                Origin = listing.Origin(indexNames),
                Yanked = listing.IsWithdrawn(entry.Version),
                InstalledYanked = listing.IsWithdrawn(installedVersion),
                SdkCompatibility = sdk,
            });
        }

        var totalCount = result.Count;
        var maxPageSize = Math.Max(100, options.Value.GalleryPageSize);
        var (page, pageSize) = Paging.ClampPage(
            filter.Page,
            filter.PageSize > 0 ? filter.PageSize : options.Value.GalleryPageSize,
            maxPageSize);
        var items = result
            .ApplyPage(page, pageSize, maxPageSize)
            .ToList();

        return new WidgetGalleryPageDto(items, totalCount, page, pageSize);
    }

    public async Task<WidgetGalleryDetailDto> GetDetailAsync(Guid repoId, string widgetId, CancellationToken cancellationToken = default)
    {
        var entry = await db.WidgetCacheEntries
            .AsNoTracking()
            .Include(e => e.Repository)
            .FirstOrDefaultAsync(e => e.RepositoryId == repoId && e.WidgetId == widgetId, cancellationToken)
            ?? throw new WidgetNotFoundException(widgetId);

        var manifestJson = await ReadBlobAsync(entry.ManifestKey, cancellationToken);
        WidgetManifestEntry? manifestEntry = manifestJson != null ? ParseManifest(manifestJson) : null;
        manifestEntry = manifestEntry ?? throw new WidgetNotFoundException(widgetId);

        var contentJson = await ReadBlobAsync(entry.ContentKey, cancellationToken);
        var extendedManifest = contentJson != null ? ParseExtended(contentJson) : null;
        var category = extendedManifest?.Category;
        var screenshotUrl = extendedManifest?.Screenshots?.FirstOrDefault();

        var installCountQuery = db.WidgetInstallations
            .AsNoTracking()
            .Where(i => i.RepositoryId == repoId && i.WidgetId == widgetId);
        var installCount = await installCountQuery.CountAsync(cancellationToken);

        var latestInstall = await db.WidgetInstallations
            .AsNoTracking()
            .Where(i => i.RepositoryId == repoId && i.WidgetId == widgetId)
            .OrderByDescending(i => i.InstalledUtc)
            .FirstOrDefaultAsync(cancellationToken);

        var installedVersion = latestInstall?.InstalledVersion;
        var listing = (await IndexWithdrawals.LoadAsync(db, [entry.Repository.OwnerIndexId], cancellationToken))
            .Of(entry.Repository);

        var sdk = WidgetSdkCompatibility.Judge(contentJson, manifestEntry.Name, host);

        string? sourceUrl = null;
        if (!string.IsNullOrWhiteSpace(entry.Repository.Url))
        {
            sourceUrl = $"{entry.Repository.Url.TrimEnd('/')}/blob/{entry.Repository.Branch}/{manifestEntry.ManifestFile}";
        }

        return new WidgetGalleryDetailDto(
            entry.WidgetId,
            entry.RepositoryId,
            entry.Repository.Name,
            entry.Repository.TrustLevel.ToString(),
            manifestEntry.Name,
            entry.Version,
            manifestEntry.Tags ?? [],
            manifestEntry.Author,
            manifestEntry.Description,
            entry.IsTampered,
            installedVersion,
            Admits(sdk) && listing.OffersUpdate(installedVersion, entry.Version),
            contentJson ?? "{}",
            category,
            screenshotUrl,
            installCount,
            entry.FetchedUtc,
            extendedManifest?.MinBackendVersion,
            extendedManifest?.ChangelogUrl,
            sourceUrl,
            listing.IsWithdrawn(entry.Version),
            listing.IsWithdrawn(installedVersion))
        {
            SdkCompatibility = sdk,
        };
    }

    public async Task<IReadOnlyCollection<WidgetGalleryInstalledDto>> GetInstalledAsync(CancellationToken cancellationToken = default)
    {
        var installations = await db.WidgetInstallations
            .AsNoTracking()
            .Include(i => i.Repository)
            .OrderByDescending(i => i.InstalledUtc)
            .ToListAsync(cancellationToken);

        var withdrawals = await IndexWithdrawals.LoadAsync(db, installations.Select(i => i.Repository.OwnerIndexId), cancellationToken);
        var result = new List<WidgetGalleryInstalledDto>();
        foreach (var inst in installations)
        {
            var sdk = await JudgeInstalledAsync(inst.Id, inst.WidgetId, cancellationToken);
            result.Add(new WidgetGalleryInstalledDto(
                inst.Id,
                inst.RepositoryId,
                inst.Repository.Name,
                inst.WidgetId,
                inst.InstalledVersion,
                inst.InstalledUtc,
                0,
                withdrawals.Of(inst.Repository).IsWithdrawn(inst.InstalledVersion))
            {
                SdkCompatibility = sdk,
            });
        }

        return result;
    }

    public async Task<IReadOnlyCollection<InstalledWidgetChoiceDto>> GetInstalledChoicesAsync(CancellationToken cancellationToken = default)
    {
        var installations = await db.WidgetInstallations
            .AsNoTracking()
            .OrderByDescending(i => i.InstalledUtc)
            .Select(i => new
            {
                i.Id,
                i.RepositoryId,
                i.WidgetId,
                i.InstalledVersion,
            })
            .ToListAsync(cancellationToken);

        var result = new List<InstalledWidgetChoiceDto>(installations.Count);
        foreach (var installation in installations)
        {
            var name = await ReadInstalledNameAsync(installation.Id, installation.WidgetId, cancellationToken);
            result.Add(new InstalledWidgetChoiceDto(
                installation.Id,
                installation.RepositoryId,
                installation.WidgetId,
                name,
                installation.InstalledVersion)
            {
                SdkCompatibility = await JudgeAsync(WidgetInstallation.InstallationContentKey(installation.Id), name, cancellationToken),
            });
        }

        return result;
    }

    public async Task<WidgetGalleryUpdateCheckDto> CheckForUpdatesAsync(Guid installationId, CancellationToken cancellationToken = default)
    {
        var installation = await db.WidgetInstallations
            .AsNoTracking()
            .Include(i => i.Repository)
            .FirstOrDefaultAsync(i => i.Id == installationId, cancellationToken)
            ?? throw new WidgetInstallationNotFoundException(installationId);

        var latest = await db.WidgetCacheEntries
            .AsNoTracking()
            .Where(e => e.RepositoryId == installation.RepositoryId && e.WidgetId == installation.WidgetId)
            .FirstOrDefaultAsync(cancellationToken);

        var latestVersion = latest?.Version ?? installation.InstalledVersion;
        var listing = (await IndexWithdrawals.LoadAsync(db, [installation.Repository.OwnerIndexId], cancellationToken))
            .Of(installation.Repository);
        var sdk = latest is null ? null : await JudgeAsync(latest.ContentKey, installation.WidgetId, cancellationToken);
        var hasUpdate = latest is { IsTampered: false } && Admits(sdk) && listing.OffersUpdate(installation.InstalledVersion, latestVersion);

        return new WidgetGalleryUpdateCheckDto(
            hasUpdate, installation.InstalledVersion, latestVersion, listing.IsWithdrawn(latestVersion))
        {
            SdkCompatibility = sdk,
        };
    }

    private async Task<string> ReadInstalledNameAsync(Guid installationId, string widgetId, CancellationToken cancellationToken)
    {
        var manifestJson = await ReadBlobAsync(WidgetInstallation.InstallationManifestKey(installationId), cancellationToken);
        var name = manifestJson == null ? null : ParseManifest(manifestJson)?.Name;
        return string.IsNullOrWhiteSpace(name) ? widgetId : name;
    }

    private async Task<WidgetSdkCompatibilityDto?> JudgeAsync(string contentKey, string widgetName, CancellationToken cancellationToken) =>
        WidgetSdkCompatibility.Judge(await ReadBlobAsync(contentKey, cancellationToken), widgetName, host);

    private async Task<WidgetSdkCompatibilityDto?> JudgeInstalledAsync(Guid installationId, string widgetId, CancellationToken cancellationToken)
    {
        var contentJson = await ReadBlobAsync(WidgetInstallation.InstallationContentKey(installationId), cancellationToken);
        if (!WidgetSdkCompatibility.NeedsJudging(contentJson))
            return null;

        var name = await ReadInstalledNameAsync(installationId, widgetId, cancellationToken);
        return WidgetSdkCompatibility.Judge(contentJson, name, host);
    }

    private static bool Admits(WidgetSdkCompatibilityDto? sdk) => sdk is not { Compatible: false };

    private async Task<string?> ReadBlobAsync(string key, CancellationToken ct)
    {
        var bytes = await WidgetStorage.GetBytesAsync(key, ct);
        return bytes == null ? null : Encoding.UTF8.GetString(bytes);
    }

    private static WidgetManifestEntry? ParseManifest(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<WidgetManifestEntry>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static WidgetGalleryItemDto BuildItem(WidgetCacheEntry entry, WidgetManifestEntry manifestEntry, string? installedVersion,
        bool updateAvailable, string? category, string? screenshotUrl, int installCount) =>
        new WidgetGalleryItemDto(
            entry.WidgetId,
            entry.RepositoryId,
            entry.Repository.Name,
            entry.Repository.TrustLevel.ToString(),
            manifestEntry.Name,
            entry.Version,
            manifestEntry.Tags ?? [],
            manifestEntry.Author,
            manifestEntry.Description,
            entry.IsTampered,
            installedVersion,
            updateAvailable,
            category,
            screenshotUrl,
            installCount,
            entry.FetchedUtc);

    private async Task<WidgetManifestEntry?> ReadManifestEntryAsync(WidgetCacheEntry entry, CancellationToken cancellationToken)
    {
        var manifestJson = await ReadBlobAsync(entry.ManifestKey, cancellationToken);
        return manifestJson == null ? null : ParseManifest(manifestJson);
    }

    private static bool MatchesCategory(WidgetGalleryFilterDto filter, WidgetManifestEntry manifestEntry, string? category)
    {
        if (!string.IsNullOrWhiteSpace(filter.Category) &&
            !string.Equals(category, filter.Category, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrWhiteSpace(filter.Category) && category == null
            && (manifestEntry.Tags == null || !manifestEntry.Tags.Contains(filter.Category, StringComparer.OrdinalIgnoreCase)))
            return false;

        return true;
    }

    private static bool MatchesSearch(WidgetGalleryFilterDto filter, WidgetManifestEntry manifestEntry)
    {
        if (string.IsNullOrWhiteSpace(filter.Search))
            return true;

        var searchLower = filter.Search;
        var nameMatch = manifestEntry.Name.Contains(searchLower, StringComparison.OrdinalIgnoreCase);
        var descMatch = manifestEntry.Description?.Contains(searchLower, StringComparison.OrdinalIgnoreCase) ?? false;
        var tagMatch = manifestEntry.Tags?.Any(t => t.Contains(searchLower, StringComparison.OrdinalIgnoreCase)) ?? false;
        return nameMatch || descMatch || tagMatch;
    }

    private bool MatchesCompatibility(WidgetGalleryFilterDto filter, WidgetExtendedManifest? extendedManifest, WidgetSdkCompatibilityDto? sdk)
    {
        if (string.IsNullOrWhiteSpace(filter.CompatibilityStatus))
            return true;

        var compat = sdk is null
            ? ComputeCompatibilityStatus(extendedManifest)
            : sdk.Compatible ? Compatible : NeedsUpdate;
        return string.Equals(compat, filter.CompatibilityStatus, StringComparison.OrdinalIgnoreCase);
    }

    private static WidgetExtendedManifest? ParseExtended(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<WidgetExtendedManifest>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private string ComputeCompatibilityStatus(WidgetExtendedManifest? manifest)
    {
        if (manifest == null) return Compatible;
        var range = CompatibilityRange.Parse(manifest.MinBackendVersion, manifest.MaxBackendVersion);
        if (!range.IsConstrained) return Compatible;
        return range.Includes(appVersion.Version) ? Compatible : NeedsUpdate;
    }

    private sealed class WidgetExtendedManifest
    {
        public string? Category { get; set; }
        public string[]? Screenshots { get; set; }
        public string? MinBackendVersion { get; set; }
        public string? MaxBackendVersion { get; set; }
        public string? ChangelogUrl { get; set; }
    }
}
