using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Application.Configuration;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Blueprints;
using Reeve.Application.Common;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.PluginAbstractions.ObjectStorage;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

using ReeveWorkflow.Abstractions;
namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintMarketplaceService(
    ReeveDbContext db,
    WorkflowService workflowService,
    WorkflowDraftPublisher draftPublisher,
    IAuditWriter auditWriter,
    ISystemClock clock,
    IOptions<BlueprintMarketplaceOptions> marketplaceOptions,
    IObjectStorageProvider objectStorageProvider,
    IAuthorizationService authorizationService,
    IOptions<BlueprintsOptions> blueprintsOptions,
    IFeatureConfig<IndexesConfig> indexes,
    Reeve.Application.Configuration.IDeploymentCapabilities capabilities,
    WorkflowBlockRegistry blockRegistry) : IBlueprintMarketplaceService
{
    private static readonly JsonSerializerOptions CaseInsensitiveJson = new() { PropertyNameCaseInsensitive = true };

    private BlueprintMarketplaceOptions Options => marketplaceOptions.Value;

    private IObjectStorage MarketplaceStorage => objectStorageProvider.ForCore("blueprint-marketplace");

    private IObjectStorage BlueprintCacheStorage => objectStorageProvider.ForCore("blueprint-cache");

    public async Task<BlueprintMarketplaceListDto> ListAsync(
        BlueprintMarketplaceListRequest request,
        CancellationToken cancellationToken = default)
    {
        var (page, pageSize) = Paging.ClampPage(
            request.Page,
            request.PageSize ?? Options.MarketplacePageSize,
            Math.Max(100, Options.MarketplacePageSize));

        var query = db.BlueprintCacheEntries
            .AsNoTracking()
            .Include(e => e.Repository)
            .Where(e => e.Repository.Enabled)
            .AsQueryable();

        if (request.RepoId.HasValue)
            query = query.Where(e => e.RepositoryId == request.RepoId.Value);

        var allEntries = await query.ToListAsync(cancellationToken);

        var installCounts = await db.BlueprintInstalls
            .AsNoTracking()
            .Where(i => !i.IsDeleted)
            .GroupBy(i => new { i.RepositoryId, i.BlueprintSlug })
            .Select(g => new { g.Key.RepositoryId, g.Key.BlueprintSlug, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var installCountMap = installCounts.ToDictionary(
            x => (x.RepositoryId, x.BlueprintSlug),
            x => x.Count);

        var recentThreshold = clock.UtcNow.AddDays(-Options.RecentUpdatesDays);

        var items = new List<BlueprintMarketplaceItemDto>();
        foreach (var entry in allEntries)
        {
            var item = await BuildListItemAsync(entry, request, installCountMap, recentThreshold, cancellationToken);
            if (item is not null)
                items.Add(item);
        }

        var repositories = allEntries.Select(e => e.Repository).DistinctBy(r => r.Id).ToDictionary(r => r.Id);
        var withdrawals = await IndexWithdrawals.LoadAsync(db, repositories.Values.Select(r => r.OwnerIndexId), cancellationToken);
        var indexNames = MarketplaceIndexPrecedence.EnabledNames(indexes);
        items = items
            .Select(i =>
            {
                var listing = withdrawals.Of(repositories[i.RepositoryId], i.BlueprintSlug);
                return i with { Origin = listing.Origin(indexNames), Yanked = listing.IsWithdrawn(i.Version) };
            })
            .ToList();

        var totalCount = items.Count;
        var paged = items
            .OrderByDescending(i => i.InstallCount)
            .ThenBy(i => i.Name)
            .ApplyPage(page, pageSize, Math.Max(100, Options.MarketplacePageSize))
            .ToArray();

        return new BlueprintMarketplaceListDto(paged, totalCount, page, pageSize);
    }

    private async Task<BlueprintMarketplaceItemDto?> BuildListItemAsync(
        BlueprintCacheEntry entry,
        BlueprintMarketplaceListRequest request,
        Dictionary<(Guid RepositoryId, string BlueprintSlug), int> installCountMap,
        DateTimeOffset recentThreshold,
        CancellationToken cancellationToken)
    {
        var manifestJson = await ReadCacheBlobAsync(entry.ManifestKey, cancellationToken);
        if (manifestJson == null)
            return null;

        BlueprintManifestEntry? manifest = null;
        try
        {
            manifest = JsonSerializer.Deserialize<BlueprintManifestEntry>(
                manifestJson,
                CaseInsensitiveJson);
        }
        catch
        {
            return null;
        }

        if (manifest is null)
            return null;

        var category = ExtractCategory(manifestJson);
        if (!string.IsNullOrWhiteSpace(request.Category) &&
            !string.Equals(category, request.Category, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var q = request.Search;
            var matchName = manifest.Name.Contains(q, StringComparison.OrdinalIgnoreCase);
            var matchDesc = manifest.Description?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false;
            var matchTags = manifest.Tags?.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)) ?? false;
            if (!matchName && !matchDesc && !matchTags)
                return null;
        }

        if (request.HasRecentUpdates == true && entry.FetchedUtc < recentThreshold)
            return null;

        installCountMap.TryGetValue((entry.RepositoryId, entry.BlueprintId), out var count);

        return new BlueprintMarketplaceItemDto(
            BlueprintSlug: entry.BlueprintId,
            RepositoryId: entry.RepositoryId,
            RepositoryName: entry.Repository.Name,
            Name: manifest.Name,
            Description: manifest.Description,
            Category: category,
            Version: entry.Version,
            Tags: manifest.Tags ?? [],
            Author: manifest.Author,
            InstallCount: count,
            LastUpdatedUtc: entry.FetchedUtc,
            SourceDeepLinkUrl: BuildSourceDeepLink(entry.Repository, manifest.File, entry.Repository.LastCommitSha));
    }

    public async Task<BlueprintMarketplaceDetailDto> GetDetailAsync(
        Guid repoId,
        string blueprintSlug,
        CancellationToken cancellationToken = default)
    {
        var entry = await db.BlueprintCacheEntries
            .AsNoTracking()
            .Include(e => e.Repository)
            .FirstOrDefaultAsync(e => e.RepositoryId == repoId && e.BlueprintId == blueprintSlug, cancellationToken)
            ?? throw new BlueprintNotFoundException(blueprintSlug);

        var manifestJson = await ReadCacheBlobAsync(entry.ManifestKey, cancellationToken);
        var contentJson = await ReadCacheBlobAsync(entry.ContentKey, cancellationToken);

        BlueprintManifestEntry? manifest = null;
        if (manifestJson != null)
        {
            try
            {
                manifest = JsonSerializer.Deserialize<BlueprintManifestEntry>(
                    manifestJson,
                    CaseInsensitiveJson);
            }
            catch { }
        }

        if (manifest is null)
            throw new BlueprintNotFoundException(blueprintSlug);

        var installCount = await GetInstallCountAsync(repoId, blueprintSlug, cancellationToken);
        var category = ExtractCategory(manifestJson!);
        var changelog = ExtractChangelog(contentJson ?? "{}");

        var inputsSchemaJson = contentJson != null
            ? BuildInputsSchemaJson(entry.BlueprintId, contentJson)
            : null;

        var listing = await ListingOfAsync(entry.Repository, blueprintSlug, cancellationToken);

        return new BlueprintMarketplaceDetailDto(
            BlueprintSlug: entry.BlueprintId,
            RepositoryId: entry.RepositoryId,
            RepositoryName: entry.Repository.Name,
            Name: manifest.Name,
            Description: manifest.Description,
            Category: category,
            Version: entry.Version,
            Tags: manifest.Tags ?? [],
            Author: manifest.Author,
            Changelog: changelog,
            InstallCount: installCount,
            LastUpdatedUtc: entry.FetchedUtc,
            SourceDeepLinkUrl: BuildSourceDeepLink(entry.Repository, manifest.File, entry.Repository.LastCommitSha),
            ContentJson: contentJson ?? "{}",
            InputsSchemaJson: inputsSchemaJson,
            Yanked: listing.IsWithdrawn(entry.Version));
    }

    private async Task<IndexListing> ListingOfAsync(
        BlueprintRepository repository, string blueprintId, CancellationToken cancellationToken) =>
        (await IndexWithdrawals.LoadAsync(db, [repository.OwnerIndexId], cancellationToken)).Of(repository, blueprintId);

    public async Task<int> GetInstallCountAsync(
        Guid repoId,
        string blueprintSlug,
        CancellationToken cancellationToken = default)
    {
        return await db.BlueprintInstalls
            .AsNoTracking()
            .CountAsync(i => i.RepositoryId == repoId && i.BlueprintSlug == blueprintSlug && !i.IsDeleted, cancellationToken);
    }

    public async Task<IReadOnlyCollection<BlueprintVersionDto>> GetInstalledVersionsAsync(
        Guid userId,
        Guid repoId,
        string blueprintSlug,
        CancellationToken cancellationToken = default)
    {
        var cachedEntry = await db.BlueprintCacheEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.RepositoryId == repoId && e.BlueprintId == blueprintSlug, cancellationToken);

        var repository = await db.BlueprintRepositories.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == repoId, cancellationToken);
        var listing = repository is null
            ? IndexListing.None
            : await ListingOfAsync(repository, blueprintSlug, cancellationToken);

        var installs = await db.BlueprintInstalls
            .AsNoTracking()
            .Where(i => i.RepositoryId == repoId && i.BlueprintSlug == blueprintSlug && i.InstalledByUserId == userId)
            .OrderByDescending(i => i.InstalledAtUtc)
            .ToListAsync(cancellationToken);

        var result = new List<BlueprintVersionDto>();

        if (cachedEntry is not null)
        {
            result.Add(new BlueprintVersionDto(
                Version: cachedEntry.Version,
                InstalledAtUtc: null,
                IsCurrentCached: true,
                IsInstalled: installs.Any(i => i.Version == cachedEntry.Version && !i.IsDeleted),
                IsSoftDeleted: false,
                Yanked: listing.IsWithdrawn(cachedEntry.Version)));
        }

        foreach (var install in installs)
        {
            if (cachedEntry is not null && install.Version == cachedEntry.Version)
                continue;

            result.Add(new BlueprintVersionDto(
                Version: install.Version,
                InstalledAtUtc: install.InstalledAtUtc,
                IsCurrentCached: false,
                IsInstalled: true,
                IsSoftDeleted: install.IsDeleted,
                Yanked: listing.IsWithdrawn(install.Version)));
        }

        return result;
    }

    public async Task<IReadOnlyCollection<InstalledBlueprintDto>> GetInstalledBlueprintsAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        var installations = await db.BlueprintInstallations
            .AsNoTracking()
            .Where(i => i.InstalledByUserId == userId)
            .ToListAsync(cancellationToken);
        if (installations.Count == 0)
            return [];

        var repositoryIds = installations.Select(i => i.RepositoryId).Distinct().ToList();
        var repositories = await db.BlueprintRepositories
            .AsNoTracking()
            .Where(r => repositoryIds.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, cancellationToken);
        var withdrawals = await IndexWithdrawals.LoadAsync(db, repositories.Values.Select(r => r.OwnerIndexId), cancellationToken);

        var installHistory = await db.BlueprintInstalls
            .AsNoTracking()
            .Where(i => !i.IsDeleted && i.InstalledByUserId == userId && repositoryIds.Contains(i.RepositoryId))
            .ToListAsync(cancellationToken);
        var historyMap = installHistory
            .GroupBy(i => (i.RepositoryId, i.BlueprintSlug))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(i => i.InstalledAtUtc).ToList());

        var cacheEntries = await db.BlueprintCacheEntries
            .AsNoTracking()
            .Where(e => repositoryIds.Contains(e.RepositoryId))
            .ToListAsync(cancellationToken);
        var cacheMap = cacheEntries.ToDictionary(e => (e.RepositoryId, e.BlueprintId));

        var result = new List<InstalledBlueprintDto>();
        foreach (var group in installations.GroupBy(i => (i.RepositoryId, i.BlueprintId)))
        {
            var installation = group.OrderByDescending(i => i.InstalledUtc).First();
            historyMap.TryGetValue(group.Key, out var history);
            var latestInstall = history?[0];

            string? manifestJson = null;
            if (cacheMap.TryGetValue(group.Key, out var cacheEntry))
                manifestJson = await ReadCacheBlobAsync(cacheEntry.ManifestKey, cancellationToken);

            var repository = repositories.GetValueOrDefault(installation.RepositoryId);
            var installedVersion = latestInstall?.Version ?? installation.InstalledVersion;
            var listing = repository is null ? IndexListing.None : withdrawals.Of(repository, installation.BlueprintId);

            result.Add(new InstalledBlueprintDto(
                InstallId: latestInstall?.Id,
                RepositoryId: installation.RepositoryId,
                RepositoryName: repository?.Name,
                BlueprintSlug: installation.BlueprintId,
                BlueprintName: ExtractNameFromManifest(manifestJson) ?? installation.BlueprintId,
                InstalledVersion: installedVersion,
                InstalledAtUtc: latestInstall?.InstalledAtUtc ?? installation.InstalledUtc,
                InstalledByUserId: userId,
                PriorVersionCount: Math.Max(0, (history?.Count ?? 0) - 1),
                LeftCatalogue: cacheEntry is null,
                InstalledYanked: listing.IsWithdrawn(installedVersion)));
        }

        return result.OrderBy(r => r.BlueprintName).ToArray();
    }

    public async Task RecordInstallAsync(
        Guid repositoryId,
        string blueprintSlug,
        string version,
        string contentSnapshotJson,
        string inputBindingsJson,
        Guid installedByUserId,
        CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;

        var install = new BlueprintInstall(
            id: Guid.NewGuid(),
            repositoryId: repositoryId,
            blueprintSlug: blueprintSlug,
            version: version,
            installedAtUtc: now,
            installedByUserId: installedByUserId);

        db.BlueprintInstalls.Add(install);
        await db.SaveChangesAsync(cancellationToken);

        var snapshot = new MarketplaceInstallSnapshot(contentSnapshotJson, inputBindingsJson);
        await BlueprintInstallHistory.WriteSnapshotAsync(MarketplaceStorage, install, snapshot, cancellationToken);

        await PruneOldInstallsAsync(repositoryId, blueprintSlug, installedByUserId, cancellationToken);
    }

    public async Task<BlueprintUninstallResponse> UninstallAsync(
        Guid userId, Guid repoId, string blueprintSlug, bool deleteWorkflow,
        CancellationToken cancellationToken = default)
    {
        var installs = await db.BlueprintInstalls
            .Where(i => i.RepositoryId == repoId && i.BlueprintSlug == blueprintSlug && !i.IsDeleted
                && i.InstalledByUserId == userId)
            .ToListAsync(cancellationToken);

        var provenance = await db.BlueprintInstallations
            .Where(i => i.RepositoryId == repoId && i.BlueprintId == blueprintSlug && i.InstalledByUserId == userId)
            .ToListAsync(cancellationToken);

        if (installs.Count == 0 && provenance.Count == 0)
            throw new BlueprintNotFoundException(blueprintSlug);

        var workflowIds = provenance.Select(p => p.WorkflowId).Distinct().ToList();
        var now = clock.UtcNow;

        db.BlueprintInstallations.RemoveRange(provenance);
        foreach (var install in installs)
            install.SoftDelete(now);
        await db.SaveChangesAsync(cancellationToken);

        var deletedWorkflowIds = new List<Guid>();
        var retainedWorkflowIds = new List<Guid>();
        foreach (var workflowId in workflowIds)
        {
            if (!deleteWorkflow)
            {
                retainedWorkflowIds.Add(workflowId);
                continue;
            }

            try
            {
                await workflowService.DeleteWorkflowAsync(userId, workflowId, cancellationToken);
                deletedWorkflowIds.Add(workflowId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                retainedWorkflowIds.Add(workflowId);
            }
        }

        await auditWriter.WriteAsync(new AuditEntry(userId, "blueprint.uninstalled", "Blueprint", repoId,
            new { blueprintSlug, installsRemoved = installs.Count, deletedWorkflowIds, retainedWorkflowIds }),
            cancellationToken);

        return new BlueprintUninstallResponse(blueprintSlug, installs.Count, deletedWorkflowIds, retainedWorkflowIds);
    }

    public async Task<BlueprintRollbackResponse> RollbackAsync(
        Guid userId,
        Guid homeId,
        Guid repoId,
        string blueprintSlug,
        string targetVersion,
        bool approveScripts = false,
        CancellationToken cancellationToken = default)
    {
        var priorInstall = await db.BlueprintInstalls
            .AsNoTracking()
            .Where(i => i.RepositoryId == repoId && i.BlueprintSlug == blueprintSlug && i.Version == targetVersion
                && i.InstalledByUserId == userId)
            .OrderByDescending(i => i.InstalledAtUtc)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException(
                $"No prior install found for blueprint '{blueprintSlug}' version '{targetVersion}'");

        var currentInstall = await db.BlueprintInstalls
            .AsNoTracking()
            .Where(i => i.RepositoryId == repoId && i.BlueprintSlug == blueprintSlug && !i.IsDeleted
                && i.InstalledByUserId == userId)
            .OrderByDescending(i => i.InstalledAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

        var fromVersion = currentInstall?.Version ?? "(unknown)";

        var priorSnapshot = await ReadMarketplaceBlobAsync(priorInstall.ObjectStorageKey, cancellationToken);
        var trustLevel = (await db.BlueprintRepositories.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == repoId, cancellationToken))?.TrustLevel
            ?? throw new InvalidOperationException($"Blueprint repository '{repoId}' not found");

        var scriptGate = new BlueprintScriptGate(authorizationService, auditWriter, capabilities, blockRegistry);
        var gateRequest = new BlueprintGateRequest(userId, blueprintSlug, trustLevel, approveScripts, "blueprint-rollback");
        var gated = await scriptGate.GateContentAsync(
            gateRequest, blueprintsOptions.Value.EffectiveMaxManifestSizeBytes, isTampered: false,
            priorSnapshot?.ContentSnapshotJson is { Length: > 0 } snapshotJson ? snapshotJson : null,
            cancellationToken);
        var contentSnapshotJson = gated.ContentJson;

        var storedBindings = BuildBindingsDictionary(ParseBindings(priorSnapshot!.InputBindingsJson ?? "{}"));

        WorkflowResponse workflow;
        IReadOnlyList<DroppedWorkflowSecretResponse> droppedSecrets;
        BlueprintInstall rollbackInstall;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            try
            {
                var exportDto = gated.Export;

                var inputDefinitions = ParseInputDefinitions(blueprintSlug, contentSnapshotJson);
                var bindings = BlueprintDefaultBindings.Apply(storedBindings, inputDefinitions);
                var workflowJson = exportDto.DefinitionJson ?? "{}";
                var (remappedJson, _) = BlueprintGuidRemapper.Remap(workflowJson);
                var resolvedJson = inputDefinitions.Count > 0
                    ? BlueprintPlaceholderResolver.Resolve(remappedJson, bindings, inputDefinitions)
                    : remappedJson;

                await scriptGate.GateScriptsAsync(gateRequest, resolvedJson, cancellationToken);

                var resolvedExport = exportDto with { DefinitionJson = resolvedJson };

                var (rollbackDeviceMapping, rollbackRoomMapping) =
                    BlueprintBindings.BuildLocalReferenceMappings(inputDefinitions, bindings);

                var importRequest = new WorkflowImportRequest(
                    resolvedExport,
                    resolvedExport.Name,
                    null,
                    DeviceIdMapping: rollbackDeviceMapping,
                    RoomIdMapping: rollbackRoomMapping);

                var imported = await workflowService.ImportWorkflowAsync(userId, importRequest, cancellationToken);
                workflow = imported.Workflow;
                droppedSecrets = imported.DroppedSecrets;

                rollbackInstall = new BlueprintInstall(
                    id: Guid.NewGuid(),
                    repositoryId: repoId,
                    blueprintSlug: blueprintSlug,
                    version: targetVersion,
                    installedAtUtc: clock.UtcNow,
                    installedByUserId: userId);

                db.BlueprintInstalls.Add(rollbackInstall);
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch
            {
                await transaction.RollbackAsync(cancellationToken);
                throw;
            }
        }

        var published = (await draftPublisher.PublishAsync(userId, [workflow.Id]))[0];

        var rollbackSnapshot = new MarketplaceInstallSnapshot(contentSnapshotJson, priorSnapshot.InputBindingsJson ?? "{}");
        await BlueprintInstallHistory.WriteSnapshotAsync(MarketplaceStorage, rollbackInstall, rollbackSnapshot, CancellationToken.None);

        await PruneOldInstallsAsync(repoId, blueprintSlug, userId, CancellationToken.None);

        await auditWriter.WriteAsync(
            new AuditEntry(
                userId,
                "blueprint.rolled_back",
                "Blueprint",
                null,
                new { repositoryId = repoId, blueprintSlug, fromVersion, toVersion = targetVersion }),
            CancellationToken.None);

        return new BlueprintRollbackResponse(
            WorkflowId: workflow.Id,
            WorkflowName: workflow.Name,
            FromVersion: fromVersion,
            ToVersion: targetVersion,
            Outcome: published.Outcome,
            VersionId: published.VersionId,
            VersionNumber: published.VersionNumber,
            Diagnostics: published.Diagnostics)
        {
            DroppedSecrets = droppedSecrets,
        };
    }

    private Task PruneOldInstallsAsync(Guid repositoryId, string blueprintSlug, Guid userId, CancellationToken cancellationToken)
        => BlueprintInstallHistory.PruneAsync(
            db, clock, Options.KeepLastVersions, repositoryId, blueprintSlug, userId, cancellationToken);

    private static string? ExtractCategory(string manifestEntryJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(manifestEntryJson);
            if (doc.RootElement.TryGetProperty("category", out var cat) && cat.ValueKind == JsonValueKind.String)
                return cat.GetString();
        }
        catch { }
        return null;
    }

    private static string? ExtractChangelog(string contentJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(contentJson);
            if (doc.RootElement.TryGetProperty("changelog", out var cl) && cl.ValueKind == JsonValueKind.String)
                return cl.GetString();
        }
        catch { }
        return null;
    }

    private static string? ExtractNameFromManifest(string? manifestEntryJson)
    {
        if (string.IsNullOrWhiteSpace(manifestEntryJson))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(manifestEntryJson);
            if (doc.RootElement.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String)
                return nm.GetString();
        }
        catch { }
        return null;
    }

    private static Dictionary<string, object?>? ParseBindings(string inputBindingsJson)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(
                inputBindingsJson,
                CaseInsensitiveJson);
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, object?> BuildBindingsDictionary(
        IReadOnlyDictionary<string, object?>? source)
        => source == null
            ? new Dictionary<string, object?>()
            : source.ToDictionary(kv => kv.Key, kv => kv.Value);

    private static IReadOnlyList<BlueprintInputDefinition> ParseInputDefinitions(string blueprintId, string contentJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(contentJson);
            return BlueprintInputSchemaValidator.ValidateAndParse(blueprintId, doc.RootElement);
        }
        catch (InvalidBlueprintInputSchemaException)
        {
            throw;
        }
        catch
        {
            return [];
        }
    }

    internal static string? BuildInputsSchemaJson(string blueprintId, string contentJson)
    {
        JsonNode? inputsNode;
        try
        {
            using var doc = JsonDocument.Parse(contentJson);
            if (!doc.RootElement.TryGetProperty("inputs", out var inputsEl))
                return null;
            inputsNode = JsonNode.Parse(inputsEl.GetRawText());
        }
        catch
        {
            return null;
        }

        if (inputsNode is not JsonArray inputsArray)
            return inputsNode?.ToJsonString();

        Dictionary<string, IReadOnlyList<CapabilityKind>> kindByName;
        try
        {
            kindByName = ParseInputDefinitions(blueprintId, contentJson)
                .Where(i => i.Selector is CapabilitySelector { RequiredCapabilityKinds: not null })
                .ToDictionary(
                    i => i.Name,
                    i => ((CapabilitySelector)i.Selector).RequiredCapabilityKinds!);
        }
        catch
        {
            return inputsArray.ToJsonString();
        }

        if (kindByName.Count == 0)
            return inputsArray.ToJsonString();

        foreach (var node in inputsArray)
        {
            if (node is not JsonObject obj)
                continue;
            if (obj["name"]?.GetValue<string>() is not string name || !kindByName.TryGetValue(name, out var kinds))
                continue;
            if (obj["selector"] is not JsonObject selector || selector["type"]?.GetValue<string>() != "capability")
                continue;

            selector["capabilityKinds"] = new JsonArray([.. kinds.Select(k => (JsonNode?)JsonValue.Create(k.ToString()))]);
        }

        return inputsArray.ToJsonString();
    }

    internal static string? BuildSourceDeepLink(BlueprintRepository repo, string? file, string? commitRef)
    {
        if (string.IsNullOrWhiteSpace(file))
            return null;

        if (!Uri.TryCreate(repo.Url, UriKind.Absolute, out var uri))
            return null;

        var refPart = string.IsNullOrWhiteSpace(commitRef) ? repo.Branch : commitRef;
        var filePath = file.TrimStart('/');

        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/');
            if (segments.Length < 2)
                return null;
            var owner = segments[0];
            var repoName = segments[1];
            return $"https://github.com/{owner}/{repoName}/blob/{refPart}/{filePath}";
        }
        else if (uri.Host.Equals("gitlab.com", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath.Trim('/').Split('/');
            if (segments.Length < 2)
                return null;
            var owner = segments[0];
            var repoName = segments[1];
            return $"https://gitlab.com/{owner}/{repoName}/-/blob/{refPart}/{filePath}";
        }

        return null;
    }

    private async Task<string?> ReadCacheBlobAsync(string key, CancellationToken ct)
    {
        var bytes = await BlueprintCacheStorage.GetBytesAsync(key, ct);
        return bytes == null ? null : Encoding.UTF8.GetString(bytes);
    }

    private async Task<MarketplaceInstallSnapshot?> ReadMarketplaceBlobAsync(string key, CancellationToken ct)
    {
        var bytes = await MarketplaceStorage.GetBytesAsync(key, ct);
        if (bytes == null) return null;
        try
        {
            var json = Encoding.UTF8.GetString(bytes);
            return JsonSerializer.Deserialize<MarketplaceInstallSnapshot>(json,
                CaseInsensitiveJson);
        }
        catch { return null; }
    }
}

internal sealed record MarketplaceInstallSnapshot(
    string ContentSnapshotJson,
    string InputBindingsJson);
