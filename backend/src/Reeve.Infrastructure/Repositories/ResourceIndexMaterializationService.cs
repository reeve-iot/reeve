using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Widgets;

namespace Reeve.Infrastructure.Repositories;

internal sealed class ResourceIndexMaterializationService(
    ReeveDbContext db,
    RepositoryHostPolicy hostPolicy,
    ISystemClock clock,
    Reeve.Infrastructure.Plugins.IActivePluginUpdates activeUpdates,
    ILogger<ResourceIndexMaterializationService> logger,
    Reeve.Infrastructure.ObjectStorage.IObjectStorageProvider objectStorageProvider)
{
    public sealed record MaterializeResult(
        IReadOnlyList<Guid> PluginRepoIds,
        IReadOnlyList<Guid> BlueprintRepoIds,
        IReadOnlyList<Guid> WidgetRepoIds,
        IReadOnlyList<string> Warnings);

    public async Task<MaterializeResult> MaterializeAsync(ResourceIndex index, CancellationToken cancellationToken)
    {
        var entries = await db.ResourceIndexEntries
            .Where(e => e.IndexId == index.Id)
            .OrderBy(e => e.ResourceId)
            .ThenBy(e => e.Version)
            .ThenBy(e => e.Ref)
            .ThenBy(e => e.Source)
            .ThenBy(e => e.Repo)
            .ToListAsync(cancellationToken);

        var warnings = new List<string>();
        var pluginRepoIds = new List<Guid>();
        var blueprintRepoIds = new List<Guid>();
        var widgetRepoIds = new List<Guid>();

        var indexHost = TryGetHost(index.Url);

        var desiredPluginSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unmappedYankedPluginIds = new HashSet<string>(StringComparer.Ordinal);
        await MaterializePluginsAsync(index, entries, desiredPluginSlugs, unmappedYankedPluginIds, pluginRepoIds, warnings, cancellationToken);

        var desiredBlueprintUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await MaterializeBlueprintsAsync(index, entries, indexHost, desiredBlueprintUrls, blueprintRepoIds, warnings, cancellationToken);

        var desiredWidgetUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unmappedYankedWidgetIds = new HashSet<string>(StringComparer.Ordinal);
        await MaterializeWidgetsAsync(index, entries, indexHost, desiredWidgetUrls, unmappedYankedWidgetIds, widgetRepoIds, warnings, cancellationToken);

        AddUnsupportedResourceTypeWarnings(entries, warnings);

        await ReapPluginsAsync(index, desiredPluginSlugs, unmappedYankedPluginIds, pluginRepoIds, cancellationToken);
        var unmappedYankedBlueprintIds = entries
            .Where(e => e.ResourceType == "blueprint" && e.Yanked && BuildBlueprintRepoUrl(e, indexHost) is null)
            .Select(e => e.ResourceId)
            .ToList();
        var removedSnapshots = await ReapBlueprintsAsync(
            index, desiredBlueprintUrls, unmappedYankedBlueprintIds, blueprintRepoIds, cancellationToken);
        await using var transaction = await WidgetRepositoryRemoval.BeginAsync(db, cancellationToken);
        await ReapWidgetsAsync(index, desiredWidgetUrls, unmappedYankedWidgetIds, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        await Reeve.Infrastructure.Blueprints.BlueprintRepositoryRemoval.DeleteSnapshotsAsync(objectStorageProvider, removedSnapshots, logger);

        if (warnings.Count > 0)
            logger.LogWarning("Resource index {IndexId} ({Name}) materialization produced {Count} warning(s): {Warnings}",
                index.Id, index.Name, warnings.Count, string.Join(" | ", warnings));

        return new MaterializeResult(pluginRepoIds, blueprintRepoIds, widgetRepoIds, warnings);
    }

    private async Task MaterializePluginsAsync(
        ResourceIndex index,
        List<ResourceIndexEntry> entries,
        HashSet<string> desiredPluginSlugs,
        HashSet<string> unmappedYankedPluginIds,
        List<Guid> pluginRepoIds,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        foreach (var entry in entries.Where(e => e.ResourceType == "plugin"))
        {
            if (!TryMapPlugin(entry, out var slug, out var provider, out var displayName, out var mapWarn))
            {
                if (entry.Yanked) unmappedYankedPluginIds.Add(entry.ResourceId);
                if (mapWarn != null && !(entry.Yanked && string.IsNullOrWhiteSpace(entry.Source))) warnings.Add(mapWarn);
                continue;
            }
            if (!IsPluginHostAllowed(slug, provider, out var hostWarn))
            {
                warnings.Add(hostWarn!);
                continue;
            }
            if (!desiredPluginSlugs.Add(slug))
            {
                warnings.Add($"plugin '{entry.ResourceId}': duplicate slug '{slug}' already materialized this pass; skipping the duplicate entry.");
                continue;
            }
            await UpsertPluginAsync(index, slug, provider, displayName, pluginRepoIds, cancellationToken);
        }
    }

    private async Task MaterializeBlueprintsAsync(
        ResourceIndex index,
        List<ResourceIndexEntry> entries,
        string? indexHost,
        HashSet<string> desiredBlueprintUrls,
        List<Guid> blueprintRepoIds,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var blueprintGroups = entries
            .Where(e => e.ResourceType == "blueprint")
            .Select(e => (Entry: e, Url: BuildBlueprintRepoUrl(e, indexHost)))
            .Where(x => x.Url != null)
            .GroupBy(x => x.Url!, StringComparer.OrdinalIgnoreCase);

        foreach (var group in blueprintGroups)
        {
            var url = group.Key;
            if (!hostPolicy.IsAllowed(url))
            {
                warnings.Add($"blueprint repo host for '{url}' is not on the allowlist (Repositories:AllowedHosts); skipping.");
                continue;
            }
            var branch = group.Select(x => x.Entry.Ref).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r))
                         ?? (string.IsNullOrWhiteSpace(index.Branch) ? "main" : index.Branch);
            desiredBlueprintUrls.Add(url);
            await UpsertBlueprintAsync(index, url, branch, ScopedCredential(index, url, warnings), blueprintRepoIds, cancellationToken);
        }
    }

    private async Task MaterializeWidgetsAsync(
        ResourceIndex index,
        List<ResourceIndexEntry> entries,
        string? indexHost,
        HashSet<string> desiredWidgetUrls,
        HashSet<string> unmappedYankedWidgetIds,
        List<Guid> widgetRepoIds,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        foreach (var entry in entries.Where(e => e.ResourceType == "widget"))
        {
            if (!TryAdmitWidget(entry, indexHost, desiredWidgetUrls, unmappedYankedWidgetIds, warnings, out var url, out var provider, out var displayName))
            {
                continue;
            }
            var widgetCredential = provider == WidgetRepositoryProvider.Release
                ? ScopedCredential(index, url, warnings)
                : index.CredentialId;
            await UpsertWidgetAsync(index, url, provider, displayName, widgetCredential, widgetRepoIds, cancellationToken);
        }
    }

    private bool TryAdmitWidget(
        ResourceIndexEntry entry,
        string? indexHost,
        HashSet<string> desiredWidgetUrls,
        HashSet<string> unmappedYankedWidgetIds,
        List<string> warnings,
        out string url,
        out WidgetRepositoryProvider provider,
        out string displayName)
    {
        if (!TryMapWidget(entry, indexHost, out url, out provider, out displayName, out var mapWarn))
        {
            if (entry.Yanked) unmappedYankedWidgetIds.Add(entry.ResourceId);
            if (mapWarn != null && !(entry.Yanked && string.IsNullOrWhiteSpace(entry.Source))) warnings.Add(mapWarn);
            return false;
        }
        if (!IsWidgetHostAllowed(url, provider, out var hostWarn))
        {
            warnings.Add(hostWarn!);
            return false;
        }
        if (!desiredWidgetUrls.Add(url))
        {
            warnings.Add($"widget '{entry.ResourceId}': duplicate url '{url}' already materialized this pass; skipping the duplicate entry.");
            return false;
        }
        return true;
    }

    private static void AddUnsupportedResourceTypeWarnings(List<ResourceIndexEntry> entries, List<string> warnings)
    {
        foreach (var unsupported in entries
            .Where(e => e.ResourceType != "plugin" && e.ResourceType != "blueprint" && e.ResourceType != "widget")
            .GroupBy(e => e.ResourceType, StringComparer.OrdinalIgnoreCase))
        {
            var count = unsupported.Count();
            warnings.Add($"resource type '{unsupported.Key}' ({count} entr{(count == 1 ? "y" : "ies")}) is advertised by this index but is not materialized yet (only plugin, blueprint and widget are supported); skipped.");
        }
    }

    public async Task PropagateIndexSettingsAsync(ResourceIndex index, CancellationToken cancellationToken)
    {
        var plugins = await db.PluginRepositories.Where(r => r.OwnerIndexId == index.Id).ToListAsync(cancellationToken);
        foreach (var r in plugins)
        {
            r.SetEnabled(index.Enabled);
            r.SetCredential(PluginCredential(index, r.Provider));
        }
        var blueprints = await db.BlueprintRepositories.Where(r => r.OwnerIndexId == index.Id).ToListAsync(cancellationToken);
        foreach (var r in blueprints)
        {
            r.UpdateSettings(null, null, null, null, enabled: index.Enabled);
            r.SetCredential(ScopedCredential(index, r.Url, warnings: null));
        }
        var widgets = await db.WidgetRepositories.Where(r => r.OwnerIndexId == index.Id).ToListAsync(cancellationToken);
        foreach (var r in widgets)
        {
            r.SetEnabled(index.Enabled);
            r.SetCredential(r.Provider == WidgetRepositoryProvider.Release
                ? ScopedCredential(index, r.Url, warnings: null)
                : index.CredentialId);
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task RemoveAllForIndexAsync(Guid indexId, CancellationToken cancellationToken)
    {
        var plugins = await db.PluginRepositories.Where(r => r.OwnerIndexId == indexId).ToListAsync(cancellationToken);
        foreach (var r in plugins.Where(r => !r.OwnerIndexAdopted))
        {
            if (await activeUpdates.ForRepositoryAsync(r.Id, cancellationToken) is { } intentId)
            {
                throw PluginUpdateInProgressException.ForRepository(r.Id, intentId);
            }

            if (await db.PluginOperations.AsNoTracking().AnyAsync(
                    operation => operation.FinishedUtc == null && operation.RepositoryId == r.Id, cancellationToken))
            {
                throw PluginUpdateInProgressException.OperationOpenForRepository(r.Id);
            }
        }

        foreach (var r in plugins)
        {
            if (r.OwnerIndexAdopted) r.SetOwnerIndex(null);
            else
            {
                await Reeve.Infrastructure.Plugins.RetiredAutoUpdateSubscriptions.AuditWithRemovalAsync(db, r, null, clock.UtcNow, cancellationToken);
                db.PluginRepositories.Remove(r);
            }
        }
        var blueprints = await db.BlueprintRepositories.Where(r => r.OwnerIndexId == indexId).ToListAsync(cancellationToken);
        var removedSnapshots = new List<string>();
        foreach (var r in blueprints)
        {
            if (r.OwnerIndexAdopted) r.SetOwnerIndex(null);
            else removedSnapshots.AddRange(await Reeve.Infrastructure.Blueprints.BlueprintRepositoryRemoval.StageAsync(db, r, cancellationToken));
        }
        await using var transaction = await WidgetRepositoryRemoval.BeginAsync(db, cancellationToken);
        var widgets = await db.WidgetRepositories.Where(r => r.OwnerIndexId == indexId).ToListAsync(cancellationToken);
        await ReleaseWidgetsAsync(widgets, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        await Reeve.Infrastructure.Blueprints.BlueprintRepositoryRemoval.DeleteSnapshotsAsync(objectStorageProvider, removedSnapshots, logger);
    }

    private async Task UpsertPluginAsync(ResourceIndex index, string slug, PluginRepositoryProvider provider,
        string displayName, List<Guid> touched, CancellationToken cancellationToken)
    {
        var credential = PluginCredential(index, provider);
        var existing = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Slug == slug, cancellationToken);
        if (existing == null)
        {
            var repo = new PluginRepository(Guid.NewGuid(), slug, displayName, null, index.Enabled,
                provider, index.CreatedByUserId, clock.UtcNow, credential, index.Id);
            ProposePublisherKey(index, repo);
            db.PluginRepositories.Add(repo);
            touched.Add(repo.Id);
            return;
        }
        if (existing.OwnerIndexId == null)
        {
            existing.SetOwnerIndex(index.Id, adopted: true);
            existing.SetCredential(credential);
            existing.SetEnabled(index.Enabled);
            ProposePublisherKey(index, existing);
            touched.Add(existing.Id);
        }
        else if (existing.OwnerIndexId == index.Id)
        {
            existing.SetCredential(credential);
            existing.SetEnabled(index.Enabled);
            ProposePublisherKey(index, existing);
            touched.Add(existing.Id);
        }
    }

    private void ProposePublisherKey(ResourceIndex index, PluginRepository repo)
        => repo.SetProposedSigningKey(
            index.PublisherPublicKeyMlDsa65,
            index.PublisherSignedByIdentifier,
            index.PublisherPublicKeyMlDsa65 is null ? null : index.Id,
            index.PublisherPublicKeyMlDsa65 is null ? null : clock.UtcNow);

    private async Task ReapPluginsAsync(ResourceIndex index, HashSet<string> desiredSlugs, HashSet<string> yankedIds,
        List<Guid> touched, CancellationToken cancellationToken)
    {
        var owned = await db.PluginRepositories.Where(r => r.OwnerIndexId == index.Id).ToListAsync(cancellationToken);
        foreach (var repo in owned)
        {
            if (desiredSlugs.Contains(repo.Slug)) continue;
            if (PluginIndexYanks.HoldsYankedEntry(repo, yankedIds))
            {
                touched.Add(repo.Id);
                continue;
            }
            if (repo.OwnerIndexAdopted)
            {
                repo.SetOwnerIndex(null);
                repo.SetProposedSigningKey(null, null, null, null);
            }
            else if (await activeUpdates.ForRepositoryAsync(repo.Id, cancellationToken) is { } intentId)
            {
                logger.LogWarning(
                    "Resource index {IndexId} no longer lists plugin repository {RepositoryId} ({Slug}), but update {IntentId} loads its module from it; it is kept until the update ends.",
                    index.Id, repo.Id, repo.Slug, intentId);
            }
            else
            {
                await Reeve.Infrastructure.Plugins.RetiredAutoUpdateSubscriptions.AuditWithRemovalAsync(db, repo, null, clock.UtcNow, cancellationToken);
                db.PluginRepositories.Remove(repo);
            }
        }
    }

    internal static bool TryMapPlugin(ResourceIndexEntry entry, out string slug, out PluginRepositoryProvider provider,
        out string displayName, out string? warning)
    {
        slug = string.Empty;
        provider = PluginRepositoryProvider.GitHub;
        displayName = entry.ResourceId;
        warning = null;

        var mapped = IndexManifestParser.PluginRepositorySlug(entry.Source, entry.Repo, entry.Ref);
        switch (entry.Source?.Trim().ToLowerInvariant())
        {
            case "oci":
                if (mapped is null)
                {
                    warning = $"plugin '{entry.ResourceId}': invalid or missing OCI ref '{entry.Ref}'.";
                    return false;
                }
                slug = mapped;
                provider = PluginRepositoryProvider.Oci;
                return true;
            case "github-release":
            case "github":
                if (mapped is null)
                {
                    warning = $"plugin '{entry.ResourceId}': missing repo for GitHub release source.";
                    return false;
                }
                slug = mapped;
                provider = PluginRepositoryProvider.GitHub;
                return true;
            default:
                warning = $"plugin '{entry.ResourceId}': unsupported source '{entry.Source}' (only oci, github-release).";
                return false;
        }
    }

    private bool IsPluginHostAllowed(string slug, PluginRepositoryProvider provider, out string? warning)
    {
        warning = null;
        switch (provider)
        {
            case PluginRepositoryProvider.Oci:
                if (OciReference.TryParse($"{slug}:latest", out var oci) && hostPolicy.IsHostAllowed(oci.Host))
                    return true;
                warning = $"OCI registry host for '{slug}' is not on the allowlist (Repositories:AllowedHosts); skipping.";
                return false;
            case PluginRepositoryProvider.GitHub:
                return true;
            default:
                var host = slug.Split('/').FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(host) && hostPolicy.IsHostAllowed(host)) return true;
                warning = $"host for plugin '{slug}' is not on the allowlist; skipping.";
                return false;
        }
    }

    private async Task UpsertBlueprintAsync(ResourceIndex index, string url, string branch, Guid? credentialId,
        List<Guid> touched, CancellationToken cancellationToken)
    {
        var existing = await db.BlueprintRepositories.FirstOrDefaultAsync(r => r.Url == url, cancellationToken);
        if (existing == null)
        {
            var name = DeriveBlueprintName(url, index.Name);
            var repo = new BlueprintRepository(Guid.NewGuid(), name, url, branch, "/", null,
                index.Enabled, OfficialResourceIndex.Is(index) ? BlueprintTrustLevel.Verified : BlueprintTrustLevel.Community, index.CreatedByUserId, clock.UtcNow,
                credentialId: credentialId, ownerIndexId: index.Id);
            db.BlueprintRepositories.Add(repo);
            touched.Add(repo.Id);
            return;
        }
        if (existing.OwnerIndexId == null)
        {
            existing.SetOwnerIndex(index.Id, adopted: true);
            existing.SetCredential(credentialId);
            existing.UpdateSettings(null, branch, null, null, enabled: index.Enabled);
            touched.Add(existing.Id);
        }
        else if (existing.OwnerIndexId == index.Id)
        {
            existing.SetCredential(credentialId);
            existing.UpdateSettings(null, branch, null, null, enabled: index.Enabled);
            if (!existing.OwnerIndexAdopted)
                existing.SetTrustLevel(OfficialResourceIndex.Is(index) ? BlueprintTrustLevel.Verified : BlueprintTrustLevel.Community);
            touched.Add(existing.Id);
        }
    }

    private async Task<IReadOnlyList<string>> ReapBlueprintsAsync(ResourceIndex index, HashSet<string> desiredUrls,
        IReadOnlyCollection<string> yankedIds, List<Guid> touched, CancellationToken cancellationToken)
    {
        var owned = await db.BlueprintRepositories.Where(r => r.OwnerIndexId == index.Id).ToListAsync(cancellationToken);
        var removedSnapshots = new List<string>();
        foreach (var repo in owned)
        {
            if (desiredUrls.Contains(repo.Url)) continue;
            if (!repo.OwnerIndexAdopted && await db.BlueprintCacheEntries
                    .AnyAsync(e => e.RepositoryId == repo.Id && yankedIds.Contains(e.BlueprintId), cancellationToken))
            {
                touched.Add(repo.Id);
                continue;
            }
            if (repo.OwnerIndexAdopted) repo.SetOwnerIndex(null);
            else removedSnapshots.AddRange(await Reeve.Infrastructure.Blueprints.BlueprintRepositoryRemoval.StageAsync(db, repo, cancellationToken));
        }
        return removedSnapshots;
    }

    private async Task UpsertWidgetAsync(ResourceIndex index, string url, WidgetRepositoryProvider provider,
        string displayName, Guid? credentialId, List<Guid> touched, CancellationToken cancellationToken)
    {
        var existing = await db.WidgetRepositories.FirstOrDefaultAsync(r => r.Url == url, cancellationToken);
        if (existing == null)
        {
            var repo = new WidgetRepository(Guid.NewGuid(), displayName, url, "main", "/", null,
                index.Enabled, OfficialResourceIndex.Is(index) ? WidgetTrustLevel.Verified : WidgetTrustLevel.Community, index.CreatedByUserId, clock.UtcNow,
                provider: provider, credentialId: credentialId, ownerIndexId: index.Id);
            db.WidgetRepositories.Add(repo);
            touched.Add(repo.Id);
            return;
        }
        if (existing.OwnerIndexId == null)
        {
            existing.SetOwnerIndex(index.Id, adopted: true);
            existing.SetCredential(credentialId);
            existing.SetEnabled(index.Enabled);
            touched.Add(existing.Id);
        }
        else if (existing.OwnerIndexId == index.Id)
        {
            existing.SetCredential(credentialId);
            existing.SetEnabled(index.Enabled);
            if (!existing.OwnerIndexAdopted)
                existing.SetTrustLevel(OfficialResourceIndex.Is(index) ? WidgetTrustLevel.Verified : WidgetTrustLevel.Community);
            touched.Add(existing.Id);
        }
    }

    private async Task ReapWidgetsAsync(ResourceIndex index, HashSet<string> desiredUrls, HashSet<string> yankedIds,
        CancellationToken cancellationToken)
    {
        var owned = await db.WidgetRepositories.Where(r => r.OwnerIndexId == index.Id).ToListAsync(cancellationToken);
        var unlisted = owned
            .Where(r => !desiredUrls.Contains(r.Url) && !(!r.OwnerIndexAdopted && yankedIds.Contains(r.Name)))
            .ToList();
        await ReleaseWidgetsAsync(unlisted, cancellationToken);
    }

    private async Task ReleaseWidgetsAsync(IReadOnlyCollection<WidgetRepository> repositories, CancellationToken cancellationToken)
    {
        var installed = await WidgetRepositoryRemoval.LockAndReadInstalledAsync(
            db, repositories.Select(r => r.Id).ToList(), cancellationToken);
        foreach (var repo in repositories)
        {
            if (repo.OwnerIndexAdopted || installed.Contains(repo.Id)) repo.SetOwnerIndex(null);
            else db.WidgetRepositories.Remove(repo);
        }
    }

    internal static bool TryMapWidget(ResourceIndexEntry entry, string? indexHost, out string url,
        out WidgetRepositoryProvider provider, out string displayName, out string? warning)
    {
        url = string.Empty;
        provider = WidgetRepositoryProvider.Oci;
        displayName = entry.ResourceId;
        warning = null;

        var source = entry.Source?.Trim().ToLowerInvariant();
        switch (source)
        {
            case "oci":
                if (string.IsNullOrWhiteSpace(entry.Ref) || !OciReference.TryParse(entry.Ref, out var oci))
                {
                    warning = $"widget '{entry.ResourceId}': invalid or missing OCI ref '{entry.Ref}'.";
                    return false;
                }
                url = $"{oci.Registry}/{oci.Repository}";
                provider = WidgetRepositoryProvider.Oci;
                return true;
            case "release":
                var releaseUrl = BuildBlueprintRepoUrl(entry, indexHost);
                if (releaseUrl == null)
                {
                    warning = $"widget '{entry.ResourceId}': missing or unresolvable repo for release source.";
                    return false;
                }
                url = releaseUrl;
                provider = WidgetRepositoryProvider.Release;
                return true;
            default:
                warning = $"widget '{entry.ResourceId}': unsupported source '{entry.Source}' (only oci, release — raw is not valid for widgets).";
                return false;
        }
    }

    private bool IsWidgetHostAllowed(string url, WidgetRepositoryProvider provider, out string? warning)
    {
        warning = null;
        if (provider == WidgetRepositoryProvider.Oci)
        {
            if (OciReference.TryParse($"{url}:latest", out var oci) && hostPolicy.IsHostAllowed(oci.Host))
                return true;
            warning = $"OCI registry host for widget '{url}' is not on the allowlist (Repositories:AllowedHosts); skipping.";
            return false;
        }
        if (hostPolicy.IsAllowed(url)) return true;
        warning = $"widget repo host for '{url}' is not on the allowlist (Repositories:AllowedHosts); skipping.";
        return false;
    }

    private static Guid? PluginCredential(ResourceIndex index, PluginRepositoryProvider provider) =>
        provider != PluginRepositoryProvider.GitHub || RepositoryAuthorization.ShouldSendCredentialTo("https://github.com/", index.Url)
            ? index.CredentialId
            : null;

    private static Guid? ScopedCredential(ResourceIndex index, string url, List<string>? warnings)
    {
        if (index.CredentialId is null || RepositoryAuthorization.CredentialCanBeScopedTo(url))
            return index.CredentialId;

        warnings?.Add($"repository '{url}' is kept without this index's credential. {RepositoryAuthorization.UnscopedCredentialDetail}");
        return null;
    }

    internal static string? BuildBlueprintRepoUrl(ResourceIndexEntry entry, string? indexHost)
    {
        var repo = entry.Repo?.Trim();
        if (string.IsNullOrWhiteSpace(repo)) return null;
        if (repo.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            repo.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return repo.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(indexHost)) return null;
        return $"https://{indexHost}/{repo.Trim('/')}";
    }

    private static string DeriveBlueprintName(string url, string indexName)
    {
        var segment = url.TrimEnd('/').Split('/').LastOrDefault() ?? url;
        var name = $"{segment} (via {indexName})";
        return name.Length > 200 ? name[..200] : name;
    }

    internal static string? TryGetHost(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null;
}
