using System.Text.Json;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NpgsqlTypes;
using Reeve.Application.Configuration;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Common;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginMarketplaceService(
    ReeveDbContext db,
    IAuthorizationService authorizationService,
    IAuditWriter auditWriter,
    ISystemClock clock,
    IPluginRepositoryService pluginRepositoryService,
    ILogger<PluginMarketplaceService> logger,
    IActivePluginUpdates activeUpdates,
    Reeve.Infrastructure.Workloads.Update.IWorkloadUpdateReviewService? workloadUpdateReview,
    ITrustedKeysSource trustedKeysSource,
    IFeatureConfig<IndexesConfig> indexes,
    IDeploymentCapabilities deploymentCapabilities) : IPluginMarketplaceService
{
    private const string AutoUpdateSubscriptionEntityType = "PluginAutoUpdateSubscription";

    public async Task<PluginMarketplaceSearchResponse> SearchAsync(
        Guid actorUserId,
        string? query,
        IReadOnlyCollection<string> capabilities,
        string? author,
        PluginMarketplaceSort sort,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        await EnsureBrowsePermissionAsync(actorUserId, cancellationToken);

        pageSize = pageSize is < 1 or > 100 ? 30 : pageSize;
        (page, pageSize) = Paging.ClampPage(page, pageSize, 100);

        var allReleases = await LoadSearchReleasesAsync(query, cancellationToken);

        var repoIds = allReleases.Select(r => r.RepositoryId).Distinct().ToList();
        var repos = await db.PluginRepositories
            .AsNoTracking()
            .Where(r => repoIds.Contains(r.Id))
            .ToListAsync(cancellationToken);
        var reposById = repos.ToDictionary(r => r.Id);

        var installCounts = await db.PluginInstallCounts
            .AsNoTracking()
            .Where(c => repoIds.Contains(c.RepositoryId))
            .ToListAsync(cancellationToken);
        var countsByRepo = installCounts
            .GroupBy(c => c.RepositoryId)
            .ToDictionary(g => g.Key, g => g.Sum(c => c.Count));

        var trustedKeys = await trustedKeysSource.ReadAsync(cancellationToken);

        var installations = await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken);

        var perRepo = allReleases
            .GroupBy(r => r.RepositoryId)
            .Select(g =>
            {
                var latest = PluginReleaseOrdering.PickLatest(g)!;
                return latest;
            })
            .ToList();

        var authorSet = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = BuildSearchItems(perRepo, reposById, countsByRepo, installations, trustedKeys, capabilities, author, authorSet);

        var yanks = await Reeve.Infrastructure.Repositories.PluginIndexYanks.ForRepositoriesAsync(db, repos, cancellationToken);
        string PrecedenceKey(PluginMarketplaceItemDto item) =>
            yanks.TryGetValue(item.RepositoryId, out var own) && own.ResourceId is { } id ? id : item.Slug;
        var precedence = await Reeve.Infrastructure.Repositories.MarketplaceIndexPrecedence.ResolveAsync(
            db, indexes, "plugin", items.Select(i => (PrecedenceKey(i), (string?)i.LatestVersion)), cancellationToken);
        items = items
            .Select(i => i with
            {
                Origin = precedence.TryGetValue(PrecedenceKey(i), out var p) ? p.Origin : i.Origin,
                Yanked = yanks.TryGetValue(i.RepositoryId, out var own) && own.IsYanked(i.LatestVersion),
            })
            .ToList();

        items = ApplyOwnerIndexOrigins(items, repos, reposById);

        items = sort switch
        {
            PluginMarketplaceSort.Installs => items.OrderByDescending(i => i.IsInstalled).ThenByDescending(i => i.InstallCount).ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase).ToList(),
            PluginMarketplaceSort.Updated => items.OrderByDescending(i => i.LastUpdatedUtc).ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase).ToList(),
            PluginMarketplaceSort.Name => items.OrderBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase).ToList(),
            _ => items,
        };

        var totalCount = items.Count;
        var paged = items.ApplyPage(page, pageSize, 100).ToList();

        return new PluginMarketplaceSearchResponse(
            Items: paged,
            Page: page,
            PageSize: pageSize,
            TotalCount: totalCount,
            AvailableAuthors: authorSet.ToList());
    }

    private async Task<List<PluginRepositoryRelease>> LoadSearchReleasesAsync(string? query, CancellationToken cancellationToken)
    {
        List<PluginRepositoryRelease> allReleases;
        if (!string.IsNullOrWhiteSpace(query))
        {
            var q = PluginMarketplaceTextQuery.ToPrefixTsQuery(query);
            allReleases = await db.PluginRepositoryReleases
                .AsNoTracking()
                .Where(r => !r.IsYanked
                    && EF.Property<NpgsqlTsVector>(r, "manifest_search_vector").Matches(EF.Functions.ToTsQuery("english", q)))
                .ToListAsync(cancellationToken);
        }
        else
        {
            allReleases = await db.PluginRepositoryReleases
                .AsNoTracking()
                .Where(r => !r.IsYanked)
                .ToListAsync(cancellationToken);
        }

        return allReleases;
    }

    private static List<PluginMarketplaceItemDto> BuildSearchItems(
        List<PluginRepositoryRelease> perRepo,
        Dictionary<Guid, PluginRepository> reposById,
        Dictionary<Guid, int> countsByRepo,
        List<PluginInstallation> installations,
        TrustedKeysConfig trustedKeys,
        IReadOnlyCollection<string> capabilities,
        string? author,
        SortedSet<string> authorSet)
    {
        var items = new List<PluginMarketplaceItemDto>(perRepo.Count);
        foreach (var latest in perRepo)
        {
            if (!reposById.TryGetValue(latest.RepositoryId, out var repo) || !repo.IsEnabled) continue;

            var manifest = TryParseManifest(latest.ManifestJson);
            if (manifest == null) continue;

            if (!string.IsNullOrWhiteSpace(manifest.Author))
                authorSet.Add(manifest.Author);

            if (!PassesSearchFilters(manifest, capabilities, author))
                continue;

            countsByRepo.TryGetValue(repo.Id, out var totalInstalls);

            var (installation, installedFromRepositoryId) = PickInstallation(installations, manifest, repo);

            items.Add(new PluginMarketplaceItemDto(
                RepositoryId: repo.Id,
                Slug: repo.Slug,
                DisplayName: manifest.DisplayName ?? repo.DisplayName,
                LatestVersion: latest.Version,
                SignatureStatus: ProjectSignatureStatus(manifest.Signature,
                    PluginSigningKeyResolver.ThatAccept(
                        PluginSigningKeyResolver.Resolve(repo.PublicKeyMlDsa65, repo.SignedByIdentifier, trustedKeys),
                        manifest.SignedBy).Count > 0),
                Capabilities: manifest.Capabilities,
                Author: manifest.Author,
                ShortDescription: Truncate(manifest.Description, 240),
                ScreenshotUrls: manifest.Screenshots,
                IconUrl: manifest.IconUrl,
                InstallCount: totalInstalls,
                LastUpdatedUtc: latest.ReleasedAtUtc,
                IsInstalled: installation is not null,
                Deployment: manifest.HasDeployment ? TryBuildDeploymentSummary(latest.ManifestJson) : null,
                InstalledVersion: installation?.InstalledVersion,
                InstalledFromRepositoryId: installedFromRepositoryId));
        }

        return items;
    }

    private static bool PassesSearchFilters(ParsedManifest manifest, IReadOnlyCollection<string> capabilities, string? author)
    {
        if (capabilities.Count > 0 && !capabilities.All(c => manifest.Capabilities.Contains(c, StringComparer.OrdinalIgnoreCase)))
            return false;

        if (!string.IsNullOrWhiteSpace(author)
            && !string.Equals(author, manifest.Author, StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    private static (PluginInstallation? Installation, Guid? InstalledFromRepositoryId) PickInstallation(
        List<PluginInstallation> installations, ParsedManifest manifest, PluginRepository repo)
    {
        var installation = PluginInstallationPrecedence.Pick(installations, manifest.PluginTypeId ?? string.Empty);
        Guid? installedFromRepositoryId = null;
        if (installation is not null && installation.RepositoryId != repo.Id)
        {
            installedFromRepositoryId = installation.RepositoryId;
            installation = null;
        }

        return (installation, installedFromRepositoryId);
    }

    private List<PluginMarketplaceItemDto> ApplyOwnerIndexOrigins(
        List<PluginMarketplaceItemDto> items,
        List<PluginRepository> repos,
        Dictionary<Guid, PluginRepository> reposById)
    {
        var ownerIndexIds = repos.Where(r => r.OwnerIndexId != null).Select(r => r.OwnerIndexId!.Value).Distinct().ToList();
        if (ownerIndexIds.Count > 0)
        {
            var indexNames = (indexes.TryGet() ?? throw new Reeve.Application.Generations.ConfigurationNotLoadedException(nameof(Reeve.Application.Generations.ConfigGroup.Indexes))).Indexes
                .Where(i => ownerIndexIds.Contains(i.Id))
                .ToDictionary(i => i.Id, i => i.Name);
            items = items
                .Select(i => reposById.TryGetValue(i.RepositoryId, out var r) && r.OwnerIndexId is Guid oid
                    && indexNames.TryGetValue(oid, out var nm)
                    ? i with { Origin = $"index:{nm}" }
                    : i)
                .ToList();
        }

        return items;
    }

    public async Task<PluginMarketplaceDetailDto?> GetDetailAsync(
        Guid actorUserId,
        Guid repositoryId,
        CancellationToken cancellationToken)
    {
        await EnsureBrowsePermissionAsync(actorUserId, cancellationToken);

        var repo = await db.PluginRepositories
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);
        if (repo == null) return null;

        var releasesRaw = await db.PluginRepositoryReleases
            .AsNoTracking()
            .Where(r => r.RepositoryId == repositoryId && !r.IsYanked)
            .ToListAsync(cancellationToken);

        var releases = PluginReleaseOrdering.OrderBySemverDesc(releasesRaw);
        var latest = PluginReleaseOrdering.PickLatest(releases)
            ?? await InstalledYankedReleaseAsync(repositoryId, cancellationToken);
        if (latest == null) return null;

        var manifest = TryParseManifest(latest.ManifestJson);
        if (manifest == null) return null;

        var installCounts = await db.PluginInstallCounts
            .AsNoTracking()
            .Where(c => c.RepositoryId == repositoryId)
            .ToListAsync(cancellationToken);
        var countByVersion = installCounts.ToDictionary(c => c.Version, c => c.Count, StringComparer.OrdinalIgnoreCase);
        var totalInstalls = installCounts.Sum(c => c.Count);

        var installedInstances = string.IsNullOrWhiteSpace(manifest.PluginTypeId)
            ? new List<PluginInstance>()
            : await db.PluginInstances
                .AsNoTracking()
                .Where(i => i.PluginTypeId == manifest.PluginTypeId)
                .OrderBy(i => i.CreatedAtUtc)
                .ThenBy(i => i.Id)
                .ToListAsync(cancellationToken);

        var subscription = string.IsNullOrWhiteSpace(manifest.PluginTypeId)
            ? null
            : await FindSubscriptionAsync(db, manifest.PluginTypeId, tracked: false, cancellationToken);

        var installation = string.IsNullOrWhiteSpace(manifest.PluginTypeId)
            ? null
            : PluginInstallationPrecedence.Pick(
                await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken),
                manifest.PluginTypeId);
        PluginInstallation? installedElsewhere = null;
        IReadOnlyList<PluginInstance> elsewhereInstances = [];
        if (installation is not null && installation.RepositoryId != repo.Id)
        {
            installedElsewhere = installation;
            elsewhereInstances = installedInstances;
            installation = null;
            installedInstances = [];
        }
        var installedVersion = installation?.InstalledVersion;

        var releaseDtos = releases.Select(r => new PluginMarketplaceReleaseDto(
            Version: r.Version,
            ReleasedAtUtc: r.ReleasedAtUtc,
            Changelog: TryParseManifest(r.ManifestJson)?.Changelog,
            InstallCount: countByVersion.TryGetValue(r.Version, out var c) ? c : 0)).ToList();

        var instanceDtos = installedInstances.Select(i => new PluginMarketplaceInstanceDto(
            PluginInstanceId: i.Id,
            DisplayName: i.DisplayName,
            IsEnabled: i.IsEnabled,
            CurrentVersion: installedVersion ?? subscription?.BaselineVersion)).ToList();

        return new PluginMarketplaceDetailDto(
            RepositoryId: repo.Id,
            Slug: repo.Slug,
            DisplayName: manifest.DisplayName ?? repo.DisplayName,
            Author: manifest.Author,
            Description: manifest.Description,
            ReadmeUrl: manifest.ReadmeUrl,
            LatestVersion: latest.Version,
            SignatureStatus: ProjectSignatureStatus(manifest.Signature,
                PluginSigningKeyResolver.ThatAccept(
                    PluginSigningKeyResolver.ResolveForRepository(repo, await trustedKeysSource.ReadAsync(cancellationToken)),
                    manifest.SignedBy).Count > 0),
            Capabilities: manifest.Capabilities,
            ScreenshotUrls: manifest.Screenshots,
            IconUrl: manifest.IconUrl,
            InstallCount: totalInstalls,
            LastUpdatedUtc: latest.ReleasedAtUtc,
            ManifestJson: latest.ManifestJson,
            Releases: releaseDtos,
            InstalledInstances: instanceDtos,
            AutoUpdateMode: (subscription?.Mode ?? PluginAutoUpdateMode.None).ToString(),
            IsInstalled: installation is not null,
            InstalledVersion: installedVersion,
            Deployment: manifest.HasDeployment ? TryBuildDeploymentSummary(latest.ManifestJson) : null,
            InstalledFrom: installedElsewhere is null ? null : new PluginMarketplaceInstalledFromDto(
                installedElsewhere.RepositoryId,
                await db.PluginRepositories.AsNoTracking()
                    .Where(r => r.Id == installedElsewhere.RepositoryId)
                    .Select(r => r.Slug)
                    .FirstOrDefaultAsync(cancellationToken) ?? installedElsewhere.RepositoryId.ToString("D"),
                installedElsewhere.InstalledVersion,
                elsewhereInstances.Select(i => new PluginMarketplaceInstanceDto(
                    PluginInstanceId: i.Id,
                    DisplayName: i.DisplayName,
                    IsEnabled: i.IsEnabled,
                    CurrentVersion: installedElsewhere.InstalledVersion)).ToList()));
    }

    private async Task<PluginRepositoryRelease?> InstalledYankedReleaseAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        var installedVersions = await db.PluginInstallations
            .AsNoTracking()
            .Where(i => i.RepositoryId == repositoryId)
            .Select(i => i.InstalledVersion)
            .ToListAsync(cancellationToken);
        if (installedVersions.Count == 0) return null;

        var installed = await db.PluginRepositoryReleases
            .AsNoTracking()
            .Where(r => r.RepositoryId == repositoryId && installedVersions.Contains(r.Version))
            .ToListAsync(cancellationToken);
        return PluginReleaseOrdering.PickLatest(installed);
    }

    public async Task<AutoUpdateSubscriptionDto> SetAutoUpdateModeAsync(
        Guid actorUserId,
        string pluginTypeId,
        string mode,
        CancellationToken cancellationToken,
        CapabilityCaller caller = CapabilityCaller.Actor)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.PluginInstall, caller, "Changing the auto-update choice of a plugin type is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        if (!Enum.TryParse<PluginAutoUpdateMode>(mode, ignoreCase: true, out var parsedMode))
            throw new ArgumentException($"Unsupported auto-update mode '{mode}'. Allowed: None, FollowLatestPatch, FollowLatestMinor.", nameof(mode));
        if (string.IsNullOrWhiteSpace(pluginTypeId))
            throw new ArgumentException("Plugin type id is required.", nameof(pluginTypeId));

        var existing = await FindSubscriptionAsync(db, pluginTypeId, tracked: true, cancellationToken);

        if (existing != null)
        {
            var previous = existing.Mode;
            existing.SetMode(parsedMode);

            var current = PluginInstallationPrecedence.Pick(
                await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken),
                existing.PluginTypeId);
            if (current is not null && current.RepositoryId != existing.RepositoryId)
            {
                await EnsureSourceRepositoryExistsAsync(current, cancellationToken);
                existing.RetargetSource(current.RepositoryId);
            }

            if (current is not null
                && AutoUpdateMatcher.BaselineAfterInstall(parsedMode, existing.BaselineVersion, current.InstalledVersion)
                    is var rebased
                && AutoUpdateMatcher.TryParse(rebased, out var rebasedVersion)
                && AutoUpdateMatcher.TryParse(existing.BaselineVersion, out var storedVersion)
                && AutoUpdateMatcher.Compare(rebasedVersion, storedVersion) < 0)
            {
                existing.RebaseTo(rebased);
            }

            await db.SaveChangesAsync(cancellationToken);

            if (previous != parsedMode)
            {
                await EmitSubscriptionAuditAsync(actorUserId, existing, isNew: false, cancellationToken);
            }
            return ToDto(existing);
        }

        var installation = PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken),
            pluginTypeId);

        if (installation is null)
        {
            throw new InvalidOperationException(
                $"Plugin type '{pluginTypeId}' has no record of the repository and version it was installed " +
                "from, so auto-update has no source to follow and no baseline to follow it from. Install it from a " +
                "marketplace repository to enable auto-update.");
        }

        await EnsureSourceRepositoryExistsAsync(installation, cancellationToken);

        var sub = new PluginAutoUpdateSubscription(
            Guid.NewGuid(),
            installation.PluginTypeId,
            installation.RepositoryId,
            installation.InstalledVersion,
            parsedMode,
            clock.UtcNow);
        db.PluginAutoUpdateSubscriptions.Add(sub);
        await db.SaveChangesAsync(cancellationToken);

        await EmitSubscriptionAuditAsync(actorUserId, sub, isNew: true, cancellationToken);
        return ToDto(sub);
    }

    public async Task<AutoUpdateSubscriptionDto?> GetAutoUpdateSubscriptionAsync(
        Guid actorUserId,
        string pluginTypeId,
        CancellationToken cancellationToken)
    {
        await EnsureBrowsePermissionAsync(actorUserId, cancellationToken);

        if (string.IsNullOrWhiteSpace(pluginTypeId)) return null;
        var sub = await FindSubscriptionAsync(db, pluginTypeId, tracked: false, cancellationToken);
        return sub == null ? null : ToDto(sub);
    }

    private static async Task<PluginAutoUpdateSubscription?> FindSubscriptionAsync(
        ReeveDbContext db, string pluginTypeId, bool tracked, CancellationToken cancellationToken)
    {
        var query = tracked ? db.PluginAutoUpdateSubscriptions : db.PluginAutoUpdateSubscriptions.AsNoTracking();
        return await query.FirstOrDefaultAsync(s => s.PluginTypeId == pluginTypeId, cancellationToken);
    }

    private async Task EnsureBrowsePermissionAsync(Guid actorUserId, CancellationToken cancellationToken)
    {
        var codes = await authorizationService.GetPermissionCodesAsync(actorUserId, cancellationToken);
        if (codes.Contains(PermissionCodes.IntegrationsRead)
            || codes.Contains(PermissionCodes.IntegrationsManage))
        {
            return;
        }

        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsRead, cancellationToken);
    }

    private async Task EnsureSourceRepositoryExistsAsync(PluginInstallation installation, CancellationToken cancellationToken)
    {
        if (!await db.PluginRepositories.AnyAsync(r => r.Id == installation.RepositoryId, cancellationToken))
        {
            throw new InvalidOperationException(
                $"The repository plugin type '{installation.PluginTypeId}' was installed from has been removed, so auto-update " +
                "has no source to follow. Install the plugin again from a marketplace repository to enable auto-update.");
        }
    }

    private async Task EmitSubscriptionAuditAsync(
        Guid actorUserId,
        PluginAutoUpdateSubscription sub,
        bool isNew,
        CancellationToken cancellationToken)
    {
        var action = sub.Mode == PluginAutoUpdateMode.None
            ? "plugin.autoupdate.unsubscribed"
            : "plugin.autoupdate.subscribed";

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, action, AutoUpdateSubscriptionEntityType, sub.Id, new
            {
                sub.PluginTypeId,
                mode = sub.Mode.ToString(),
                sub.BaselineVersion,
                isNew,
            }),
            cancellationToken);
    }

    internal static AutoUpdateSubscriptionDto ToDto(PluginAutoUpdateSubscription sub) => new(
        PluginTypeId: sub.PluginTypeId,
        Mode: sub.Mode.ToString(),
        BaselineVersion: sub.BaselineVersion,
        LastCheckedUtc: sub.LastCheckedUtc,
        LastAppliedVersion: sub.LastAppliedVersion,
        PendingApprovalVersion: sub.PendingApprovalVersion,
        PendingApprovalAnomalies: ParseAnomalyDtos(sub.PendingApprovalAnomaliesJson),
        PendingApprovalDetectedUtc: sub.PendingApprovalDetectedUtc,
        PendingApprovalIsRefusalHold: AutoUpdateHostGate.IsRefusalHold(sub),
        PendingApprovalHoldCuredByUpgrade: AutoUpdateHostGate.IsHostHold(sub));

    public async Task<AutoUpdateSubscriptionDto> ApproveAutoUpdateAsync(
        Guid actorUserId,
        string pluginTypeId,
        string reviewedVersion,
        CapabilityCaller caller = CapabilityCaller.Actor,
        CancellationToken cancellationToken = default)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.PluginInstall, caller, "Approving a parked plugin update is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var sub = await FindSubscriptionAsync(db, pluginTypeId, tracked: true, cancellationToken)
            ?? throw new PluginInstallFailedException("subscription_not_found",
                "No auto-update subscription for this plugin type.");

        if (string.IsNullOrEmpty(sub.PendingApprovalVersion))
            throw new PluginInstallFailedException("nothing_pending",
                "No parked auto-update to approve.");

        RefuseUnlessReviewed(sub.PendingApprovalVersion, reviewedVersion);
        var parkedVersion = sub.PendingApprovalVersion;
        var ackCodes = ParseAnomalyCodes(sub.PendingApprovalAnomaliesJson);

        var candidateRelease = await db.PluginRepositoryReleases.AsNoTracking()
            .FirstOrDefaultAsync(r => r.RepositoryId == sub.RepositoryId && r.Version == parkedVersion, cancellationToken);
        var parsedCandidate = candidateRelease is null ? null : TryParseManifest(candidateRelease.ManifestJson);
        var isDeploymentBearing = candidateRelease is null || parsedCandidate is null || parsedCandidate.HasDeployment;

        var instance = await PluginInstanceQueries.OldestInstanceAsync(db, sub.PluginTypeId, cancellationToken);
        Reeve.Infrastructure.Workloads.Update.WorkloadUpdateReview? typeReview = null;
        if (isDeploymentBearing && workloadUpdateReview is not null)
        {
            typeReview = await workloadUpdateReview.ReviewTypeAsync(sub.PluginTypeId, instance?.Id, parkedVersion,
                cancellationToken: cancellationToken);
            if (typeReview is not null && typeReview.Response.Instances.Count > 0)
                instance = await db.PluginInstances.AsNoTracking().FirstOrDefaultAsync(i => i.Id == typeReview.Response.ModuleInstanceId, cancellationToken);
        }

        var approvedGrant = await ApprovedGrantAsync(sub, candidateRelease, ackCodes, cancellationToken);
        await EnsureWorkloadApproveForEscalatingDeploymentAsync(actorUserId, sub, typeReview, isDeploymentBearing, parkedVersion, cancellationToken);

        var request = new InstallPluginFromRepositoryRequest(
            Version: parkedVersion,
            DisplayName: instance?.DisplayName ?? sub.PluginTypeId,
            IsEnabled: instance?.IsEnabled ?? false,
            GrantedPermissions: approvedGrant.Codes,
            GrantedDeviceTypes: approvedGrant.DeviceTypes,
            GrantedHosts: approvedGrant.Hosts,
            Config: null,
            AcknowledgedAnomalies: ackCodes,
            WorkloadConsentAcknowledged: true,
            InstanceId: instance?.Id);

        var attemptStartedUtc = clock.UtcNow;
        var installed = await pluginRepositoryService.InstallAsync(actorUserId, sub.RepositoryId, request, caller, cancellationToken);

        sub.ResetAttempts();
        if (installed?.WorkloadUpdateIntentId is null)
        {
            sub.RecordAppliedVersion(parkedVersion, clock.UtcNow);
        }
        else
        {
            sub.BeginAttempt(parkedVersion, attemptStartedUtc);
        }

        sub.ClearPendingApproval();
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(new AuditEntry(actorUserId, "plugin.autoupdate.approved",
            AutoUpdateSubscriptionEntityType, sub.Id,
            new { sub.PluginTypeId, approvedVersion = parkedVersion, acknowledged = ackCodes }),
            cancellationToken);

        return ToDto(sub);
    }

    private async Task<(IReadOnlyList<string> Codes, IReadOnlyList<string> DeviceTypes, IReadOnlyList<string> Hosts)>
        ApprovedGrantAsync(
            PluginAutoUpdateSubscription sub, PluginRepositoryRelease? candidateRelease, IReadOnlyList<string> ackCodes,
            CancellationToken cancellationToken)
    {
        var grant = DeploymentGrantPrecedence.ForSource(
            await db.PluginGrants.AsNoTracking().Where(g => g.RepositoryId == sub.RepositoryId).ToListAsync(cancellationToken),
            sub.RepositoryId, sub.PluginTypeId)?.GrantOfInstalledRelease();
        var grantedCodes = grant?.Codes.ToList() ?? [];
        var grantedTypes = grant?.DeviceTypes.ToList() ?? [];
        var grantedHosts = grant?.Hosts.ToList() ?? [];
        if (AutoUpdateHostChange.RequestedPermissions(candidateRelease?.ManifestJson, logger) is not { } candidate)
            return (grantedCodes, grantedTypes, grantedHosts);

        var installation = PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken), sub.PluginTypeId);
        var installed = await AutoUpdateHostChange.InstalledRequestAsync(db, installation, logger, cancellationToken);
        AutoUpdateApprovedGrant.EnsureParkListedForcedCodes(
            grantedCodes, candidate, ParkedMissingRequiredCodes(sub.PendingApprovalAnomaliesJson));
        var hosts = ackCodes.Contains(PluginAnomalyCodes.HostsChanged, StringComparer.Ordinal)
            ? AutoUpdateHostChange.ApprovedHosts(sub.PluginTypeId, installed, grantedHosts, candidate.Hosts, logger)
            : grantedHosts;
        return (
            AutoUpdateApprovedGrant.Codes(grantedCodes, installed, candidate),
            AutoUpdateApprovedGrant.DeviceTypes(grantedTypes, installed, candidate),
            hosts);
    }

    private async Task<(bool RequiresApprove, string DecisionReason)> DecideWorkloadApproveRequirementAsync(
        Guid actorUserId,
        PluginAutoUpdateSubscription sub,
        Reeve.Infrastructure.Workloads.Update.WorkloadUpdateReview? typeReview,
        string parkedVersion,
        CancellationToken cancellationToken)
    {
        bool requiresApprove;
        string decisionReason;
        if (workloadUpdateReview is null)
        {
            requiresApprove = true;
            decisionReason = "diff_oracle_unavailable";
        }
        else if (typeReview is null || typeReview.Response.Instances.Count == 0)
        {
            requiresApprove = true;
            decisionReason = "no_instance_to_diff";
        }
        else
        {
            var diff = typeReview.Response;
            if (!diff.Ok)
            {
                requiresApprove = true;
                decisionReason = "diff_blocked";
            }
            else
            {
                if (diff.AnyNewRequiredParameters)
                {
                    await auditWriter.WriteAsync(
                        new AuditEntry(actorUserId, "plugin.autoupdate.approve.new_required_parameters",
                            AutoUpdateSubscriptionEntityType, sub.Id,
                            new { sub.PluginTypeId, candidateVersion = parkedVersion, reason = "new_required_parameters" }),
                        cancellationToken);
                    throw new PluginInstallFailedException(
                        "new_required_parameters",
                        "This update needs a new required configuration value that cannot be supplied from the approve action. " +
                        "Open the update dialog and resolve the new deployment settings first, then approve.");
                }

                requiresApprove = diff.AnySecurityEscalation || diff.AnyAddedWorkloadRequiresApproval;
                decisionReason = requiresApprove ? "diff_escalates" : "diff_no_escalation";
            }
        }

        return (requiresApprove, decisionReason);
    }

    private async Task EnsureWorkloadApproveForEscalatingDeploymentAsync(
        Guid actorUserId,
        PluginAutoUpdateSubscription sub,
        Reeve.Infrastructure.Workloads.Update.WorkloadUpdateReview? typeReview,
        bool isDeploymentBearing,
        string parkedVersion,
        CancellationToken cancellationToken)
    {
        if (!isDeploymentBearing)
        {
            return;
        }

        var (requiresApprove, decisionReason) = await DecideWorkloadApproveRequirementAsync(actorUserId, sub, typeReview, parkedVersion, cancellationToken);

        if (!requiresApprove)
        {
            return;
        }

        var permissionCodes = await authorizationService.GetPermissionCodesAsync(actorUserId, cancellationToken);
        var holdsApprove = permissionCodes.Contains(PermissionCodes.WorkloadsApprove, StringComparer.OrdinalIgnoreCase);

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId,
                holdsApprove ? "plugin.autoupdate.approve.escalation" : "plugin.autoupdate.approve.forbidden",
                AutoUpdateSubscriptionEntityType, sub.Id,
                new { sub.PluginTypeId, candidateVersion = parkedVersion, reason = decisionReason, requiresApprove = true, holdsApprove }),
            cancellationToken);

        if (!holdsApprove)
        {
            await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.WorkloadsApprove, cancellationToken);
        }
    }

    public async Task<AutoUpdateSubscriptionDto> RejectAutoUpdateAsync(
        Guid actorUserId,
        string pluginTypeId,
        string reviewedVersion,
        CapabilityCaller caller = CapabilityCaller.Actor,
        CancellationToken cancellationToken = default)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.PluginInstall, caller, "Rejecting a parked plugin update is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var sub = await FindSubscriptionAsync(db, pluginTypeId, tracked: true, cancellationToken)
            ?? throw new PluginInstallFailedException("subscription_not_found",
                "No auto-update subscription for this plugin type.");

        if (string.IsNullOrEmpty(sub.PendingApprovalVersion))
            throw new PluginInstallFailedException("nothing_pending",
                "No parked auto-update to reject.");

        RefuseUnlessReviewed(sub.PendingApprovalVersion, reviewedVersion);
        var rejected = sub.PendingApprovalVersion;
        sub.AdvanceBaselineWithoutInstall(rejected, clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(new AuditEntry(actorUserId, "plugin.autoupdate.rejected",
            AutoUpdateSubscriptionEntityType, sub.Id, new { sub.PluginTypeId, rejectedVersion = rejected }),
            cancellationToken);

        return ToDto(sub);
    }

    private static void RefuseUnlessReviewed(string parkedVersion, string reviewedVersion)
    {
        if (!string.Equals(parkedVersion, reviewedVersion?.Trim(), StringComparison.Ordinal))
            throw new PluginInstallFailedException(PluginInstallFailedException.PendingVersionChangedReason,
                $"The parked auto-update is now version {parkedVersion}, not the version {reviewedVersion} that was reviewed. Review {parkedVersion} again before deciding.");
    }

    public async Task RecordRolloutAbandonedAsync(Guid intentId, bool rollbackRequested, CancellationToken cancellationToken = default)
    {
        if (!rollbackRequested || await activeUpdates.IntentAsync(intentId, cancellationToken) is not { } intent)
        {
            return;
        }

        var sub = await FindSubscriptionAsync(db, intent.PluginTypeId, tracked: true, cancellationToken);
        if (sub is null || sub.AutoUpdateAttemptStartedUtc is not null)
        {
            return;
        }

        var installed = PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken), sub.PluginTypeId)?.InstalledVersion;
        if (!AutoUpdateDecline.Applies(sub, intent.ToVersion, AutoUpdateMatcher.Higher(sub.BaselineVersion, installed)))
        {
            return;
        }

        sub.BeginAttempt(intent.ToVersion, clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static IReadOnlyList<string> ParseAnomalyCodes(string? anomaliesJson)
    {
        if (string.IsNullOrWhiteSpace(anomaliesJson)) return Array.Empty<string>();
        try
        {
            using var doc = JsonDocument.Parse(anomaliesJson);
            return doc.RootElement.EnumerateArray()
                .Select(e => e.TryGetProperty("Code", out var c) ? c.GetString() : null)
                .Where(s => !string.IsNullOrEmpty(s))
                .Select(s => s!)
                .ToList();
        }
        catch { return Array.Empty<string>(); }
    }

    private static List<string> ParkedMissingRequiredCodes(string? anomaliesJson)
        => ParseAnomalyDtos(anomaliesJson)?
            .Where(anomaly => anomaly.Code == PluginRequiredPermissionsMissingException.RequiredPermissionsMissingReason)
            .SelectMany(anomaly => (anomaly.Candidate ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList() ?? [];

    private static List<PluginUpdateAnomalyDto>? ParseAnomalyDtos(string? anomaliesJson)
    {
        if (string.IsNullOrWhiteSpace(anomaliesJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(anomaliesJson);
            var result = new List<PluginUpdateAnomalyDto>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var code      = e.TryGetProperty("Code",      out var cp) ? cp.GetString() : null;
                var severity  = e.TryGetProperty("Severity",  out var sp) ? sp.GetString() : null;
                var previous  = e.TryGetProperty("Previous",  out var pp) ? pp.GetString() : null;
                var candidate = e.TryGetProperty("Candidate", out var ca) ? ca.GetString() : null;
                if (code is not null && severity is not null)
                    result.Add(new PluginUpdateAnomalyDto(code, severity, previous, candidate));
            }
            return result.Count > 0 ? result : null;
        }
        catch { return null; }
    }

    private static string? Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return text;
        return text.Length <= max ? text : text[..max] + "…";
    }

    internal static string ProjectSignatureStatus(string? manifestSignature, bool hasCandidateKey)
    {
        if (string.IsNullOrWhiteSpace(manifestSignature))
            return "Unsigned";

        return PluginArtifactVerification.PredictSignatureStatus(manifestSignature, hasCandidateKey)
            == SignatureStatus.Verified
                ? "Signed"
                : "Unverified";
    }

    public sealed record ParsedManifest(
        string? PluginTypeId,
        string? DisplayName,
        string? Description,
        string? Author,
        IReadOnlyList<string> Capabilities,
        IReadOnlyList<string> Screenshots,
        string? IconUrl,
        string? ReadmeUrl,
        string? Changelog,
        string? Signature,
        bool HasDeployment = false,
        string? SignedBy = null);

    private static List<string> ReadStrings(JsonElement root, string name)
    {
        var values = new List<string>();
        if (root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    values.Add(item.GetString()!);
        }

        return values;
    }

    private static bool DeclaresWorkloads(JsonElement root) =>
        root.TryGetProperty("deployment", out var dep) &&
        dep.ValueKind == JsonValueKind.Object &&
        dep.TryGetProperty("workloads", out var wls) &&
        wls.ValueKind == JsonValueKind.Array &&
        wls.GetArrayLength() > 0;

    internal static ParsedManifest? TryParseManifest(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string? ReadString(string name) =>
                root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

            var capabilities = ReadStrings(root, "capabilities");
            var screenshots = ReadStrings(root, "screenshots");
            var hasDeployment = DeclaresWorkloads(root);

            return new ParsedManifest(
                PluginTypeId: ReadString("pluginTypeId")?.Trim(),
                DisplayName: ReadString("displayName"),
                Description: ReadString("description"),
                Author: ReadString("author"),
                Capabilities: capabilities,
                Screenshots: screenshots,
                IconUrl: ReadString("iconUrl"),
                ReadmeUrl: ReadString("readmeUrl"),
                Changelog: ReadString("changelog"),
                Signature: Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(json).Signature,
                HasDeployment: hasDeployment,
                SignedBy: ReadString("signedBy"));
        }
        catch (JsonException ex)
        {
            System.Diagnostics.Debug.WriteLine($"Marketplace: dropping unparseable manifest row ({ex.Message}).");
            return null;
        }
    }

    internal static WorkloadDeploymentSummary? TryBuildDeploymentSummary(string? manifestJson)
    {
        if (string.IsNullOrWhiteSpace(manifestJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(manifestJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("deployment", out var dep) || dep.ValueKind != JsonValueKind.Object)
                return null;

            var model = Reeve.Workloads.Manifest.DeploymentManifestParser.Parse(dep, Reeve.PluginDeployment.ReeveManifestExtensionValidator.Registered, out _);
            return Reeve.Infrastructure.Plugins.Workloads.WorkloadDeploymentSummaryBuilder.Build(model);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private readonly ILogger<PluginMarketplaceService> logger = logger;
}
