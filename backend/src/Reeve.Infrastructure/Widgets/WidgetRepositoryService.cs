using Reeve.Application.Configuration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Repositories;
using Reeve.Application.Versioning;
using Reeve.Application.Widgets;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Repositories.Sync;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions.ObjectStorage;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Widgets;

internal sealed class WidgetRepositoryService(
    ReeveDbContext db,
    IAuditWriter auditWriter,
    ISystemClock clock,
    IHttpClientFactory httpClientFactory,
    IObjectStorageProvider objectStorageProvider,
    Reeve.Infrastructure.Repositories.RepositoryHostPolicy hostPolicy,
    IRepositoryCredentialStore credentialStore,
    IOciArtifactClient ociClient,
    SsrfGuard ssrfGuard,
    IBlockedEgressRecorder blockedEgressRecorder,
    IFeatureConfig<IndexesConfig> indexesConfig,
    IDeploymentCapabilities capabilities,
    IRepositorySyncs repositorySyncs,
    IHostRuntimeVersion host) : IWidgetRepositoryService
{
    private const string WidgetRepositoryAuditEntity = "WidgetRepository";

    private static readonly JsonSerializerOptions CaseInsensitiveJson = new() { PropertyNameCaseInsensitive = true };

    private const int MaxWidgetsPerManifest = 100;
    private const int MaxWidgetFileSizeBytes = 1024 * 1024;

    private IObjectStorage WidgetStorage => objectStorageProvider.ForCore("widgets");

    public async Task<WidgetRepositoryDto> AddRepositoryAsync(Guid userId, AddWidgetRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Adding a widget repository is refused.");
        if (!Enum.TryParse<WidgetRepositoryProvider>(request.Provider, ignoreCase: true, out var provider)
            || !Enum.IsDefined(provider))
            throw new InvalidWidgetRepositoryUrlException(request.Url);

        if (provider == WidgetRepositoryProvider.Release
            && request.CredentialId is not null
            && !RepositoryAuthorization.CredentialCanBeScopedTo(request.Url))
            throw new InvalidWidgetRepositoryUrlException(
                request.Url, RepositoryAuthorization.UnscopedCredentialReason, RepositoryAuthorization.UnscopedCredentialDetail);

        ValidateProviderUrl(userId, request, provider);

        if (!Enum.TryParse<WidgetTrustLevel>(request.TrustLevel, ignoreCase: true, out var trustLevel))
            trustLevel = WidgetTrustLevel.Community;

        if (request.CredentialId is Guid credentialId
            && !await RepositoryAuthorization.CredentialIsAssignableAsync(db, credentialId, cancellationToken))
            throw new InvalidWidgetRepositoryUrlException(
                request.Url, RepositoryAuthorization.UnassignableCredentialReason, RepositoryAuthorization.UnassignableCredentialDetail);
        await RepositoryAuthorization.EnsureCredentialHostCoversAsync(
            db, request.CredentialId, CredentialAddress(request.Url, provider), cancellationToken);

        var repo = new WidgetRepository(
            Guid.NewGuid(), request.Name, request.Url,
            string.IsNullOrWhiteSpace(request.Branch) ? "main" : request.Branch,
            "/", rawUrlTemplate: null,
            true, trustLevel, userId, clock.UtcNow,
            credentialId: request.CredentialId, provider: provider);

        db.WidgetRepositories.Add(repo);
        await db.SaveChangesAsync(cancellationToken);
        _ = repositorySyncs.StartDueAsync();

        await auditWriter.WriteAsync(new AuditEntry(userId, "widget_repository.created", WidgetRepositoryAuditEntity, repo.Id, new { repo.Name }), cancellationToken);

        return MapToDto(repo);
    }

    private static string CredentialAddress(string url, WidgetRepositoryProvider provider) =>
        provider == WidgetRepositoryProvider.Oci
        && Reeve.Application.Repositories.OciReference.TryParse($"{url}:latest", out var oci)
            ? oci.Registry
            : url;

    private void ValidateProviderUrl(Guid userId, AddWidgetRepositoryRequest request, WidgetRepositoryProvider provider)
    {
        if (provider == WidgetRepositoryProvider.Oci)
        {
            if (!Reeve.Application.Repositories.OciReference.TryParse($"{request.Url}:latest", out var oci))
                throw new InvalidWidgetRepositoryUrlException(request.Url);
            if (!hostPolicy.IsHostAllowed(oci.Host))
                throw new InvalidWidgetRepositoryUrlException(request.Url, detail: RepositoryHostPolicy.HostRefusalDetail(oci.Host));
        }
        else
        {
            try { ssrfGuard.ValidateUrl(request.Url); }
            catch (SsrfBlockedException ex)
            {
                blockedEgressRecorder.Record(new BlockedEgressSignal(
                    Host: ex.Host,
                    Port: ex.Port,
                    Scheme: Uri.TryCreate(request.Url, UriKind.Absolute, out var blockedUri) ? blockedUri.Scheme : null,
                    ResolvedIp: ex.ResolvedIp?.ToString(),
                    Reason: ex.Reason.ToString(),
                    Subsystem: "core:widgets",
                    PluginTypeId: null,
                    PluginInstanceId: null,
                    WorkflowExecutionId: null,
                    ActorUserId: userId));
                throw new InvalidWidgetRepositoryUrlException(request.Url, detail: ex.RefusalDetail);
            }
            if (!hostPolicy.IsAllowed(request.Url))
                throw new InvalidWidgetRepositoryUrlException(request.Url, detail: RepositoryHostPolicy.RefusalDetail(request.Url));
        }
    }

    public async Task<IReadOnlyCollection<WidgetRepositoryDto>> GetRepositoriesAsync(CancellationToken cancellationToken = default)
    {
        var repos = await db.WidgetRepositories
            .AsNoTracking()
            .OrderBy(r => r.Name)
            .ToListAsync(cancellationToken);

        return repos.Select(MapToDto).ToArray();
    }

    public async Task DeleteRepositoryAsync(Guid userId, Guid repoId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        var repo = await db.WidgetRepositories
            .FirstOrDefaultAsync(r => r.Id == repoId, cancellationToken)
            ?? throw new WidgetRepositoryNotFoundException(repoId);
        if (repo.OwnerIndexId is null)
            capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Removing a widget repository is refused.");
        indexesConfig.EnsureNotOwnedByDeclared(repo.OwnerIndexId);

        var metadata = new { repo.Id, repo.Name, repo.Url, repo.Branch };
        await using (var transaction = await WidgetRepositoryRemoval.BeginAsync(db, cancellationToken))
        {
            var installed = await WidgetRepositoryRemoval.LockAndReadInstalledAsync(db, [repo.Id], cancellationToken);
            if (installed.Contains(repo.Id))
                throw new WidgetRepositoryInUseException(repo.Name, installed[repo.Id]);

            db.WidgetRepositories.Remove(repo);
            await db.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);
        }

        await auditWriter.WriteAsync(new AuditEntry(userId, "widget_repository.deleted", WidgetRepositoryAuditEntity, repo.Id, metadata), cancellationToken);
    }

    public async Task<WidgetRepositoryDto> UpdateRepositoryAsync(Guid userId, Guid repoId, UpdateWidgetRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Editing a widget repository is refused.");
        var repo = await db.WidgetRepositories
            .FirstOrDefaultAsync(r => r.Id == repoId, cancellationToken)
            ?? throw new WidgetRepositoryNotFoundException(repoId);
        indexesConfig.EnsureNotOwnedByAnyIndex(repo.OwnerIndexId);

        ValidateRepositoryUrl(repo.Url, request.RawUrlTemplate ?? repo.RawUrlTemplate);

        repo.UpdateSettings(request.Name, request.Branch, request.Path, request.RawUrlTemplate, request.Enabled);
        await db.SaveChangesAsync(cancellationToken);
        _ = repositorySyncs.StartDueAsync();

        await auditWriter.WriteAsync(new AuditEntry(userId, "widget_repository.updated", WidgetRepositoryAuditEntity, repo.Id, new { repo.Name, repo.Url, repo.Branch, repo.Enabled }), cancellationToken);

        return MapToDto(repo);
    }

    public async Task SyncRepositoryAsync(Guid? userId, Guid repoId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        var repo = await db.WidgetRepositories
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == repoId, cancellationToken)
            ?? throw new WidgetRepositoryNotFoundException(repoId);
        if (repo.OwnerIndexId is null)
            capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Syncing a widget repository is refused.");

        var result = await repositorySyncs.SyncAsync(
            RepositorySyncKind.Widget, repo.Id, userId, RepositorySyncTrigger.Requested, cancellationToken);
        if (result.FailureMessage is { } failure)
            await auditWriter.WriteAsync(new AuditEntry(userId, "widget_repository.synced", WidgetRepositoryAuditEntity, repo.Id, new { repo.Name, LastSyncStatus = WidgetSyncStatus.Error, repo.LastCommitSha, LastSyncError = failure }), cancellationToken);
        result.ThrowIfNotSynced(() => new WidgetRepositoryNotFoundException(repo.Id));
    }

    public async Task<IReadOnlyCollection<WidgetSummaryDto>> ListWidgetsAsync(
        string? tag, Guid? repoId, string? trust, string? search,
        CancellationToken cancellationToken = default)
    {
        var query = db.WidgetCacheEntries
            .AsNoTracking()
            .Include(e => e.Repository)
            .Where(e => e.Repository.Enabled)
            .AsQueryable();

        if (repoId.HasValue)
            query = query.Where(e => e.RepositoryId == repoId.Value);

        if (!string.IsNullOrWhiteSpace(trust) && Enum.TryParse<WidgetTrustLevel>(trust, ignoreCase: true, out var trustLevel))
            query = query.Where(e => e.Repository.TrustLevel == trustLevel);

        var entries = await query.ToListAsync(cancellationToken);

        var installations = await db.WidgetInstallations
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var installationMap = installations
            .GroupBy(i => (i.RepositoryId, i.WidgetId))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(i => i.InstalledUtc).First());

        var withdrawals = await IndexWithdrawals.LoadAsync(db, entries.Select(e => e.Repository.OwnerIndexId), cancellationToken);
        var result = new List<WidgetSummaryDto>();
        foreach (var entry in entries)
        {
            var manifestJson = await ReadWidgetBlobAsync(entry.ManifestKey, cancellationToken);
            if (manifestJson == null)
                continue;

            var manifestEntry = TryDeserializeManifestEntry(manifestJson);
            if (manifestEntry == null)
                continue;

            if (!MatchesTagAndSearch(manifestEntry, tag, search))
                continue;

            installationMap.TryGetValue((entry.RepositoryId, entry.WidgetId), out var installation);
            var listing = withdrawals.Of(entry.Repository);
            var sdk = await JudgeAsync(entry.ContentKey, manifestEntry.Name, cancellationToken);

            result.Add(new WidgetSummaryDto(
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
                installation?.InstalledVersion,
                Admits(sdk) && listing.OffersUpdate(installation?.InstalledVersion, entry.Version),
                listing.IsWithdrawn(entry.Version),
                listing.IsWithdrawn(installation?.InstalledVersion))
            {
                SdkCompatibility = sdk,
            });
        }

        return result;
    }

    private static WidgetManifestEntry? TryDeserializeManifestEntry(string manifestJson)
    {
        try
        {
            return JsonSerializer.Deserialize<WidgetManifestEntry>(manifestJson,
                CaseInsensitiveJson);
        }
        catch
        {
            return null;
        }
    }

    private static bool MatchesTagAndSearch(WidgetManifestEntry manifestEntry, string? tag, string? search)
    {
        if (!string.IsNullOrWhiteSpace(tag) && (manifestEntry.Tags == null || !manifestEntry.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)))
            return false;

        if (!string.IsNullOrWhiteSpace(search))
        {
            var searchLower = search;
            if (!manifestEntry.Name.Contains(searchLower, StringComparison.OrdinalIgnoreCase) &&
                !(manifestEntry.Description?.Contains(searchLower, StringComparison.OrdinalIgnoreCase) ?? false))
                return false;
        }

        return true;
    }

    public async Task<WidgetDetailsDto> GetWidgetDetailsAsync(Guid repoId, string widgetId, CancellationToken cancellationToken = default)
    {
        var entry = await db.WidgetCacheEntries
            .AsNoTracking()
            .Include(e => e.Repository)
            .FirstOrDefaultAsync(e => e.RepositoryId == repoId && e.WidgetId == widgetId, cancellationToken)
            ?? throw new WidgetNotFoundException(widgetId);

        var manifestJson = await ReadWidgetBlobAsync(entry.ManifestKey, cancellationToken);
        var contentJson = await ReadWidgetBlobAsync(entry.ContentKey, cancellationToken);

        WidgetManifestEntry? manifestEntry = null;
        try
        {
            if (manifestJson != null)
                manifestEntry = JsonSerializer.Deserialize<WidgetManifestEntry>(manifestJson,
                    CaseInsensitiveJson);
        }
        catch { }

        if (manifestEntry == null)
            throw new WidgetNotFoundException(widgetId);

        var installation = await db.WidgetInstallations
            .AsNoTracking()
            .Where(i => i.RepositoryId == repoId && i.WidgetId == widgetId)
            .OrderByDescending(i => i.InstalledUtc)
            .FirstOrDefaultAsync(cancellationToken);

        var listing = (await IndexWithdrawals.LoadAsync(db, [entry.Repository.OwnerIndexId], cancellationToken))
            .Of(entry.Repository);
        var sdk = WidgetSdkCompatibility.Judge(contentJson, manifestEntry.Name, host);

        return new WidgetDetailsDto(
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
            installation?.InstalledVersion,
            Admits(sdk) && listing.OffersUpdate(installation?.InstalledVersion, entry.Version),
            contentJson ?? "{}",
            listing.IsWithdrawn(entry.Version),
            listing.IsWithdrawn(installation?.InstalledVersion))
        {
            SdkCompatibility = sdk,
        };
    }

    public async Task<WidgetInstallationDto> InstallWidgetAsync(
        Guid userId, Guid repoId, string widgetId,
        CancellationToken cancellationToken = default)
    {
        var entry = await db.WidgetCacheEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.RepositoryId == repoId && e.WidgetId == widgetId, cancellationToken)
            ?? throw new WidgetNotFoundException(widgetId);

        if (entry.IsTampered)
            throw new WidgetTamperedOrUnavailableException(widgetId);

        var installation = new WidgetInstallation(
            Guid.NewGuid(), repoId, widgetId,
            entry.Version, null,
            clock.UtcNow, userId);

        var copiedKeys = new List<string>();
        var recorded = false;
        try
        {
            await CopyReleaseIntoInstallationAsync(entry, installation.Id, copiedKeys, cancellationToken);

            db.WidgetInstallations.Add(installation);
            recorded = true;
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception failure)
        {
            if (recorded)
                db.Entry(installation).State = EntityState.Detached;

            foreach (var copiedKey in copiedKeys)
            {
                try { await WidgetStorage.DeleteAsync(copiedKey, CancellationToken.None); }
                catch { }
            }

            if (failure is DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation } })
                throw new WidgetNotFoundException(widgetId);

            throw;
        }

        await auditWriter.WriteAsync(new AuditEntry(userId, "widget.installed", "Widget", installation.Id, new { widgetId, repoId }), cancellationToken);

        return ToDto(installation);
    }

    public async Task<WidgetInstallationDto> UpdateWidgetAsync(Guid userId, Guid installationId, CancellationToken cancellationToken = default)
    {
        var installation = await db.WidgetInstallations
            .FirstOrDefaultAsync(i => i.Id == installationId, cancellationToken)
            ?? throw new WidgetInstallationNotFoundException(installationId);

        var entry = await db.WidgetCacheEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.RepositoryId == installation.RepositoryId && e.WidgetId == installation.WidgetId, cancellationToken)
            ?? throw WidgetUpdateRefusedException.NotListed(installation.WidgetId);

        if (entry.IsTampered)
            throw new WidgetTamperedOrUnavailableException(installation.WidgetId);

        if (entry.Version == installation.InstalledVersion)
            throw WidgetUpdateRefusedException.UpToDate(installation.WidgetId, installation.InstalledVersion);

        var fromVersion = installation.InstalledVersion;
        var bundleFiles = await CopyReleaseIntoInstallationAsync(entry, installationId, [], cancellationToken);

        var keptFileKeys = bundleFiles.Select(file => WidgetInstallation.InstallationFileKey(installationId, file)).ToHashSet(StringComparer.Ordinal);
        var staleFileKeys = new List<string>();
        await foreach (var key in WidgetStorage.ListKeysAsync(WidgetInstallation.InstallationFileKey(installationId, string.Empty), cancellationToken))
        {
            if (!keptFileKeys.Contains(key))
                staleFileKeys.Add(key);
        }
        foreach (var key in staleFileKeys)
        {
            await WidgetStorage.DeleteAsync(key, cancellationToken);
        }

        installation.UpdateTo(entry.Version);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException race) when (DatabaseContention.IsLostOptimisticRace(race))
        {
            db.Entry(installation).State = EntityState.Detached;
            await DeleteInstallationFilesAsync(installationId, CancellationToken.None);
            throw new WidgetInstallationNotFoundException(installationId);
        }

        await auditWriter.WriteAsync(new AuditEntry(userId, "widget.updated", "Widget", installationId,
            new { installation.WidgetId, installation.RepositoryId, fromVersion, toVersion = entry.Version }), cancellationToken);

        return ToDto(installation);
    }

    private async Task<IReadOnlyCollection<string>> CopyReleaseIntoInstallationAsync(
        WidgetCacheEntry entry, Guid installationId, List<string> copiedKeys, CancellationToken cancellationToken)
    {
        var manifestBlob = await WidgetStorage.GetBytesAsync(entry.ManifestKey, cancellationToken);
        var contentBlob = await WidgetStorage.GetBytesAsync(entry.ContentKey, cancellationToken);
        if (manifestBlob is null || contentBlob is null)
            throw new WidgetTamperedOrUnavailableException(entry.WidgetId);

        WidgetManifestEntry? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<WidgetManifestEntry>(manifestBlob, CaseInsensitiveJson);
        }
        catch (JsonException)
        {
            manifest = null;
        }

        if (manifest is null)
            throw new WidgetTamperedOrUnavailableException(entry.WidgetId);

        EnsureRunsHere(Encoding.UTF8.GetString(contentBlob), manifest.Name);

        foreach (var bundleFile in manifest.BundleFiles)
        {
            var fileBytes = await WidgetStorage.GetBytesAsync(entry.CacheFileKeyPrefix + bundleFile, cancellationToken)
                ?? throw new WidgetTamperedOrUnavailableException(entry.WidgetId);

            var instKey = WidgetInstallation.InstallationFileKey(installationId, bundleFile);
            await WidgetStorage.PutBytesAsync(instKey, fileBytes, options: null, cancellationToken);
            copiedKeys.Add(instKey);
        }

        foreach (var (blob, installationKey) in new[]
        {
            (contentBlob, WidgetInstallation.InstallationContentKey(installationId)),
            (manifestBlob, WidgetInstallation.InstallationManifestKey(installationId)),
        })
        {
            await WidgetStorage.PutBytesAsync(installationKey, blob, options: null, cancellationToken);
            copiedKeys.Add(installationKey);
        }

        return manifest.BundleFiles;
    }

    private void EnsureRunsHere(string widgetJson, string widgetName)
    {
        EnsureValidManifest(widgetJson);
        if (WidgetSdkCompatibility.Judge(widgetJson, widgetName, host) is { Compatible: false } refused)
            throw new WidgetSdkIncompatibleException(
                refused.Reason!, refused.Message!, refused.RequiredSdkVersion!, refused.ProvidedSdkVersion);
    }

    private static void EnsureValidManifest(string widgetJson)
    {
        if (WidgetSdkCompatibility.ManifestError(widgetJson) is { } error)
            throw new InvalidWidgetManifestException(error.TrimEnd('.'));
    }

    private async Task<WidgetSdkCompatibilityDto?> JudgeAsync(string contentKey, string widgetName, CancellationToken cancellationToken) =>
        WidgetSdkCompatibility.Judge(await ReadWidgetBlobAsync(contentKey, cancellationToken), widgetName, host);

    private static bool Admits(WidgetSdkCompatibilityDto? sdk) => sdk is not { Compatible: false };

    private async Task DeleteInstallationFilesAsync(Guid installationId, CancellationToken cancellationToken)
    {
        var keys = new List<string>();
        await foreach (var key in WidgetStorage.ListKeysAsync(WidgetInstallation.InstallationKeyPrefix(installationId), cancellationToken))
        {
            keys.Add(key);
        }
        foreach (var key in keys)
        {
            await WidgetStorage.DeleteAsync(key, cancellationToken);
        }
    }

    private async Task DeleteCacheEntryFilesAsync(WidgetCacheEntry entry, CancellationToken cancellationToken)
    {
        var keys = new List<string> { entry.ManifestKey, entry.ContentKey };
        await foreach (var key in WidgetStorage.ListKeysAsync(entry.CacheFileKeyPrefix, cancellationToken))
        {
            keys.Add(key);
        }
        foreach (var key in keys)
        {
            await WidgetStorage.DeleteAsync(key, cancellationToken);
        }
    }

    private static WidgetInstallationDto ToDto(WidgetInstallation installation) => new(
        installation.Id, installation.RepositoryId, installation.WidgetId,
        installation.InstalledVersion, installation.PinnedToVersion,
        installation.InstalledUtc, installation.InstalledByUserId);

    public async Task UninstallWidgetAsync(Guid userId, Guid installationId, CancellationToken cancellationToken = default)
    {
        var installation = await db.WidgetInstallations
            .FirstOrDefaultAsync(i => i.Id == installationId, cancellationToken)
            ?? throw new WidgetInstallationNotFoundException(installationId);

        await DeleteInstallationFilesAsync(installationId, cancellationToken);

        db.WidgetInstallations.Remove(installation);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(new AuditEntry(userId, "widget.uninstalled", "Widget", installationId, new { installation.WidgetId, installation.RepositoryId }), cancellationToken);
    }

    public async Task<string> GetInstalledManifestJsonAsync(Guid installationId, CancellationToken cancellationToken = default)
    {
        return await ReadInstalledBlobAsync(installationId, WidgetInstallation.InstallationContentKey(installationId), cancellationToken);
    }

    public async Task<InstalledWidgetCompatibilityDto> GetInstalledCompatibilityAsync(Guid installationId, CancellationToken cancellationToken = default)
    {
        var contentJson = await ReadInstalledBlobAsync(installationId, WidgetInstallation.InstallationContentKey(installationId), cancellationToken);
        var manifestJson = await ReadWidgetBlobAsync(WidgetInstallation.InstallationManifestKey(installationId), cancellationToken)
            ?? throw new WidgetInstallationNotFoundException(installationId);
        var name = TryDeserializeManifestEntry(manifestJson)?.Name
            ?? throw new WidgetInstallationNotFoundException(installationId);

        return new InstalledWidgetCompatibilityDto(WidgetSdkCompatibility.Judge(contentJson, name, host));
    }

    public async Task<InstalledWidgetRuntimeContent> GetInstalledRuntimeAsync(Guid installationId, CancellationToken cancellationToken = default)
    {
        var manifestJson = await ReadInstalledBlobAsync(installationId, WidgetInstallation.InstallationManifestKey(installationId), cancellationToken);

        WidgetManifestEntry? manifestEntry;
        try
        {
            manifestEntry = JsonSerializer.Deserialize<WidgetManifestEntry>(manifestJson, CaseInsensitiveJson);
        }
        catch
        {
            throw new WidgetInstallationNotFoundException(installationId);
        }

        if (manifestEntry == null)
            throw new WidgetInstallationNotFoundException(installationId);

        return new InstalledWidgetRuntimeContent(manifestEntry.BundleFiles);
    }

    private async Task<string> ReadInstalledBlobAsync(Guid installationId, string installationKey, CancellationToken cancellationToken)
    {
        var exists = await db.WidgetInstallations
            .AsNoTracking()
            .AnyAsync(i => i.Id == installationId, cancellationToken);
        if (!exists)
            throw new WidgetInstallationNotFoundException(installationId);

        return await ReadWidgetBlobAsync(installationKey, cancellationToken)
            ?? throw new WidgetInstallationNotFoundException(installationId);
    }

    public async Task<InstalledWidgetFileContent> GetInstalledFileAsync(Guid installationId, string fileName, CancellationToken cancellationToken = default)
    {
        var key = WidgetInstallation.InstallationFileKey(installationId, fileName);
        var fileBytes = await WidgetStorage.GetBytesAsync(key, cancellationToken);

        if (fileBytes == null)
            throw new WidgetInstallationNotFoundException(installationId);

        var contentType = fileName.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
            ? "application/javascript"
            : "application/octet-stream";

        return new InstalledWidgetFileContent(fileName, fileBytes, contentType);
    }

    public async Task<InstalledWidgetRuntimeContent?> GetInstalledRuntimeFromCacheAsync(Guid repoId, string widgetId, CancellationToken cancellationToken = default)
    {
        var entry = await db.WidgetCacheEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.RepositoryId == repoId && e.WidgetId == widgetId, cancellationToken);

        if (entry == null || entry.IsTampered) return null;

        var manifestJson = await ReadWidgetBlobAsync(entry.ManifestKey, cancellationToken);
        if (manifestJson == null) return null;

        WidgetManifestEntry? manifestEntry;
        try
        {
            manifestEntry = JsonSerializer.Deserialize<WidgetManifestEntry>(manifestJson,
                CaseInsensitiveJson);
        }
        catch
        {
            return null;
        }

        if (manifestEntry == null) return null;

        return new InstalledWidgetRuntimeContent(manifestEntry.BundleFiles);
    }

    public async Task<InstalledWidgetFileContent?> GetCacheFileAsync(Guid repoId, string widgetId, string fileName, CancellationToken cancellationToken = default)
    {
        var entry = await db.WidgetCacheEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.RepositoryId == repoId && e.WidgetId == widgetId, cancellationToken);

        if (entry == null || entry.IsTampered) return null;

        var key = entry.CacheFileKeyPrefix + fileName;
        var fileBytes = await WidgetStorage.GetBytesAsync(key, cancellationToken);

        if (fileBytes == null) return null;

        var contentType = fileName.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
            ? "application/javascript"
            : "application/octet-stream";

        return new InstalledWidgetFileContent(fileName, fileBytes, contentType);
    }

    public async Task<IReadOnlyCollection<WidgetUpdateAvailableDto>> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        var installations = await db.WidgetInstallations
            .AsNoTracking()
            .Include(i => i.Repository)
            .ToListAsync(cancellationToken);

        var withdrawals = await IndexWithdrawals.LoadAsync(db, installations.Select(i => i.Repository.OwnerIndexId), cancellationToken);
        var result = new List<WidgetUpdateAvailableDto>();

        var repositoryIds = installations.Select(i => i.RepositoryId).Distinct().ToList();
        var widgetIds = installations.Select(i => i.WidgetId).Distinct().ToList();
        var listed = (await db.WidgetCacheEntries
                .AsNoTracking()
                .Where(e => repositoryIds.Contains(e.RepositoryId) && widgetIds.Contains(e.WidgetId))
                .ToListAsync(cancellationToken))
            .ToDictionary(e => (e.RepositoryId, e.WidgetId));

        foreach (var installation in installations)
        {
            var latestEntry = listed.GetValueOrDefault((installation.RepositoryId, installation.WidgetId));

            if (latestEntry == null || latestEntry.IsTampered)
                continue;

            if (withdrawals.Of(installation.Repository).OffersUpdate(installation.InstalledVersion, latestEntry.Version)
                && Admits(await JudgeAsync(latestEntry.ContentKey, installation.WidgetId, cancellationToken)))
            {
                result.Add(new WidgetUpdateAvailableDto(
                    installation.WidgetId,
                    installation.RepositoryId,
                    installation.Repository.Name,
                    installation.InstalledVersion,
                    latestEntry.Version));
            }
        }

        return result;
    }

    private async Task SyncOciWidgetAsync(WidgetRepository repo, CancellationToken cancellationToken)
    {
        try
        {
            var token = repo.CredentialId is Guid credId
                ? await credentialStore.GetTokenAsync(credId, cancellationToken)
                : null;

            var tags = await ociClient.ListTagsAsync(repo.Url, token, cancellationToken);
            var indexDigests = await IndexNamedDigests.ForOciRepositoryAsync(db, repo.OwnerIndexId, "widget", repo.Url, cancellationToken);
            if (indexDigests.ListingRefusal is { } listingRefusal)
                throw new InvalidWidgetManifestException(listingRefusal);
            var newest = indexDigests.NewestListed is { } listed
                ? tags.FirstOrDefault(indexDigests.IsNewestListed)
                    ?? throw new InvalidWidgetManifestException(
                        $"The owning index lists {listed}; the registry has no tag for it, so nothing is pulled.")
                : tags
                    .Select(t => (Tag: t, Ver: Reeve.PluginPackaging.SemVer.TryParse(t.TrimStart('v', 'V'), out var sv) ? sv : (Reeve.PluginPackaging.SemVer?)null))
                    .OrderByDescending(x => x.Ver.HasValue).ThenByDescending(x => x.Ver ?? default)
                    .Select(x => x.Tag)
                    .FirstOrDefault();
            if (newest == null)
            {
                repo.MarkSyncSuccess(repo.LastCommitSha);
                return;
            }

            var reference = $"{repo.Url}:{newest}";
            var descriptor = await ociClient.GetPluginDescriptorAsync(reference, token, cancellationToken);
            if (indexDigests.Contradicts(newest, descriptor.ManifestDigest, out var namedDigest))
                throw new InvalidWidgetManifestException(
                    $"The owning index names manifest {namedDigest} for {newest}; the registry served {descriptor.ManifestDigest}.");

            var manifestEntry = JsonSerializer.Deserialize<WidgetManifestEntry>(
                Encoding.UTF8.GetString(descriptor.ConfigBlob),
                CaseInsensitiveJson)
                ?? throw new InvalidWidgetManifestException("OCI config blob is not a valid widget manifest.");
            ValidateManifestEntry(manifestEntry);

            var tar = await ociClient.PullBlobAsync(reference, descriptor.LayerDigest, token, cancellationToken: cancellationToken);
            var files = await Reeve.Infrastructure.Plugins.OciTarExtractor.ExtractToMemoryAsync(tar, MaxWidgetFileSizeBytes * MaxWidgetsPerManifest, cancellationToken);

            await MaterializeWidgetTarAsync(repo, Encoding.UTF8.GetString(descriptor.ConfigBlob), manifestEntry, files, descriptor.LayerDigest, descriptor.ManifestDigest, cancellationToken);
        }
        catch (Exception ex)
        {
            repo.MarkSyncError(ex.Message);
            throw;
        }
    }

    private const string ReleaseManifestFileName = "reeve-widget.json";

    private async Task SyncReleaseWidgetAsync(WidgetRepository repo, CancellationToken cancellationToken)
    {
        try
        {
            var credentialWithheld = repo.CredentialId is not null && !RepositoryAuthorization.CredentialCanBeScopedTo(repo.Url);
            var token = repo.CredentialId is Guid credId && !credentialWithheld
                ? await credentialStore.GetTokenAsync(credId, cancellationToken)
                : null;
            var client = httpClientFactory.CreateClient("widgets");

            var (tag, assetUrl) = await ResolveReleaseAssetAsync(client, repo, token, cancellationToken);
            if (tag == null || assetUrl == null)
            {
                if (credentialWithheld)
                    throw new RepositoryCredentialWithheldException(repo.Url);
                repo.MarkSyncSuccess(repo.LastCommitSha);
                return;
            }

            using var assetResponse = await SendAuthorizedGetAsync(client, assetUrl, repo.Url, token, cancellationToken, "application/octet-stream");
            assetResponse.EnsureSuccessStatusCode();
            var tarBytes = await ReadBytesWithLimitAsync(assetResponse.Content, MaxWidgetFileSizeBytes * MaxWidgetsPerManifest, cancellationToken);

            var files = await Reeve.Infrastructure.Plugins.OciTarExtractor.ExtractToMemoryAsync(tarBytes, MaxWidgetFileSizeBytes * MaxWidgetsPerManifest, cancellationToken);
            if (!files.TryGetValue(ReleaseManifestFileName, out var manifestEntryBytes))
                throw new InvalidWidgetManifestException($"Release asset is missing '{ReleaseManifestFileName}'.");

            var manifestEntryJson = Encoding.UTF8.GetString(manifestEntryBytes);
            var manifestEntry = JsonSerializer.Deserialize<WidgetManifestEntry>(manifestEntryJson,
                CaseInsensitiveJson)
                ?? throw new InvalidWidgetManifestException($"'{ReleaseManifestFileName}' is not a valid widget manifest.");
            ValidateManifestEntry(manifestEntry);

            var checksum = "sha256:" + Convert.ToHexString(SHA256.HashData(tarBytes)).ToLowerInvariant();
            await MaterializeWidgetTarAsync(repo, manifestEntryJson, manifestEntry, files, checksum, tag, cancellationToken);
        }
        catch (Exception ex)
        {
            repo.MarkSyncError(ex.Message);
            throw;
        }
    }

    private static async Task<(string? Tag, string? AssetUrl)> ResolveReleaseAssetAsync(
        HttpClient client, WidgetRepository repo, string? token, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(repo.Url, UriKind.Absolute, out var uri)) return (null, null);
        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments.Length < 2) return (null, null);

        bool gitlab = uri.Host.Contains("gitlab", StringComparison.OrdinalIgnoreCase);
        var apiUrl = ReleasesApiUrl(uri, repo, segments, gitlab);

        using var response = await SendAuthorizedGetAsync(client, apiUrl, repo.Url, token, cancellationToken);
        if (!response.IsSuccessStatusCode) return (null, null);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return (null, null);

        return PickBestRelease(doc.RootElement, gitlab);
    }

    private static (string? Tag, string? AssetUrl) PickBestRelease(JsonElement releases, bool gitlab)
    {
        (string Tag, Reeve.PluginPackaging.SemVer? Ver, string Url)? best = null;
        foreach (var rel in releases.EnumerateArray())
        {
            var tag = rel.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag)) continue;

            var assetUrl = FindTarAssetUrl(rel, gitlab);
            if (assetUrl == null) continue;

            var ver = Reeve.PluginPackaging.SemVer.TryParse(tag.TrimStart('v', 'V'), out var sv) ? sv : (Reeve.PluginPackaging.SemVer?)null;
            if (IsNewerRelease(best?.Ver, best == null, ver))
                best = (tag, ver, assetUrl);
        }

        return best == null ? (null, null) : (best.Value.Tag, best.Value.Url);
    }

    private static bool IsNewerRelease(Reeve.PluginPackaging.SemVer? bestVersion, bool noBest, Reeve.PluginPackaging.SemVer? candidate) =>
        noBest || (candidate.HasValue && (!bestVersion.HasValue || candidate.Value.CompareTo(bestVersion.Value) > 0));

    private static string ReleasesApiUrl(Uri uri, WidgetRepository repo, string[] segments, bool gitlab)
    {
        if (gitlab)
        {
            var projectPath = Uri.EscapeDataString(RepositoryAuthorization.GitLabProjectPathOf(repo.Url));
            return $"{uri.Scheme}://{uri.Authority}/api/v4/projects/{projectPath}/releases";
        }

        return $"https://api.github.com/repos/{segments[0]}/{segments[1]}/releases?per_page=30";
    }

    private static bool IsTarAsset(string? name) =>
        name != null && (name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase));

    private static string? FindTarAssetUrl(JsonElement rel, bool gitlab) =>
        gitlab ? FindGitLabTarAssetUrl(rel) : FindGitHubTarAssetUrl(rel);

    private static string? OptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.GetString() : null;

    private static string? FindGitLabTarAssetUrl(JsonElement rel)
    {
        if (!rel.TryGetProperty("assets", out var assets) || !assets.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var link in links.EnumerateArray())
            if (IsTarAsset(OptionalString(link, "name")))
                return OptionalString(link, "direct_asset_url") ?? OptionalString(link, "url");

        return null;
    }

    private static string? FindGitHubTarAssetUrl(JsonElement rel)
    {
        if (!rel.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var asset in assets.EnumerateArray())
            if (IsTarAsset(OptionalString(asset, "name")))
                return OptionalString(asset, "url");

        return null;
    }

    private async Task MaterializeWidgetTarAsync(
        WidgetRepository repo,
        string manifestEntryJson,
        WidgetManifestEntry manifestEntry,
        IReadOnlyDictionary<string, byte[]> files,
        string integrityChecksum,
        string commitShaToMark,
        CancellationToken cancellationToken)
    {
        if (!files.TryGetValue(manifestEntry.ManifestFile.TrimStart('/'), out var manifestFileBytes))
            throw new InvalidWidgetManifestException($"Artifact is missing the manifest file '{manifestEntry.ManifestFile}'.");

        EnsureValidManifest(Encoding.UTF8.GetString(manifestFileBytes));

        var bundleContents = new List<(string Name, byte[] Content)>(manifestEntry.BundleFiles.Count);
        foreach (var bundleFile in manifestEntry.BundleFiles)
        {
            if (!files.TryGetValue(bundleFile.TrimStart('/'), out var content))
                throw new InvalidWidgetManifestException($"Artifact is missing bundle file '{bundleFile}'.");
            bundleContents.Add((bundleFile, content));
        }

        var isTampered = !BundleChecksumMatches(bundleContents.Select(b => b.Content), manifestEntry.Checksum);

        var now = clock.UtcNow;
        var existingEntry = await db.WidgetCacheEntries
            .FirstOrDefaultAsync(e => e.RepositoryId == repo.Id && e.WidgetId == manifestEntry.Id, cancellationToken);

        WidgetCacheEntry cacheEntry;
        if (existingEntry == null)
        {
            cacheEntry = new WidgetCacheEntry(Guid.NewGuid(), repo.Id, manifestEntry.Id, manifestEntry.Version, integrityChecksum, isTampered, now);
            db.WidgetCacheEntries.Add(cacheEntry);
        }
        else
        {
            existingEntry.Update(manifestEntry.Version, integrityChecksum, isTampered, now);
            cacheEntry = existingEntry;
        }

        await WriteWidgetBlobAsync(cacheEntry.ManifestKey, manifestEntryJson, cancellationToken);
        await WriteWidgetBlobAsync(cacheEntry.ContentKey, Encoding.UTF8.GetString(manifestFileBytes), cancellationToken);
        foreach (var (name, content) in bundleContents)
            await WidgetStorage.PutBytesAsync(cacheEntry.CacheFileKeyPrefix + name, content, options: null, cancellationToken);

        var unlistedEntries = await db.WidgetCacheEntries
            .Where(e => e.RepositoryId == repo.Id && e.WidgetId != manifestEntry.Id)
            .ToListAsync(cancellationToken);
        foreach (var unlisted in unlistedEntries)
        {
            await DeleteCacheEntryFilesAsync(unlisted, cancellationToken);
            db.WidgetCacheEntries.Remove(unlisted);
        }

        repo.MarkSyncSuccess(commitShaToMark);
    }

    internal static bool BundleChecksumMatches(IEnumerable<byte[]> bundleFiles, string? expectedChecksum)
    {
        if (string.IsNullOrWhiteSpace(expectedChecksum))
            return false;

        var expected = expectedChecksum.Trim();
        if (expected.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            expected = expected["sha256:".Length..];

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var content in bundleFiles)
            hash.AppendData(content);

        return string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expected, StringComparison.OrdinalIgnoreCase);
    }

    internal async Task SyncRepositoryInternalAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        var repo = await db.WidgetRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken)
            ?? throw new WidgetRepositoryNotFoundException(repositoryId);
        try
        {
            await SyncRepositoryInternalAsync(repo, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            db.ChangeTracker.Clear();
            var failed = await db.WidgetRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, CancellationToken.None)
                ?? throw new WidgetRepositoryNotFoundException(repositoryId);
            failed.MarkSyncError(RepositorySyncFailure.Describe(ex, cancellationToken));
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    internal async Task SyncRepositoryInternalAsync(WidgetRepository repo, CancellationToken cancellationToken)
    {
        repo.MarkSyncInProgress();

        if (repo.Provider == WidgetRepositoryProvider.Oci)
        {
            await SyncOciWidgetAsync(repo, cancellationToken);
            return;
        }

        await SyncReleaseWidgetAsync(repo, cancellationToken);
    }

    private async Task<string?> ReadWidgetBlobAsync(string key, CancellationToken ct)
    {
        var bytes = await WidgetStorage.GetBytesAsync(key, ct);
        return bytes == null ? null : Encoding.UTF8.GetString(bytes);
    }

    private async Task WriteWidgetBlobAsync(string key, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await WidgetStorage.PutBytesAsync(key, bytes, options: null, ct);
    }

    private static void ValidateRepositoryUrl(string url, string? rawUrlTemplate)
    {
        if (string.IsNullOrWhiteSpace(rawUrlTemplate))
            return;

        if (!rawUrlTemplate.Contains("{branch}", StringComparison.Ordinal) ||
            !rawUrlTemplate.Contains("{path}", StringComparison.Ordinal))
        {
            throw new InvalidWidgetRepositoryUrlException(url);
        }

        if (!Uri.TryCreate(rawUrlTemplate.Replace("{branch}", "main").Replace("{path}", "reeve-widgets.json"), UriKind.Absolute, out _))
            throw new InvalidWidgetRepositoryUrlException(url);
    }

    private static void ValidateManifestEntry(WidgetManifestEntry manifestEntry)
    {
        if (string.IsNullOrWhiteSpace(manifestEntry.Id))
            throw new InvalidWidgetManifestException("widget id is required");
        if (string.IsNullOrWhiteSpace(manifestEntry.Name))
            throw new InvalidWidgetManifestException($"widget '{manifestEntry.Id}' name is required");
        if (string.IsNullOrWhiteSpace(manifestEntry.Version))
            throw new InvalidWidgetManifestException($"widget '{manifestEntry.Id}' version is required");
        if (string.IsNullOrWhiteSpace(manifestEntry.ManifestFile))
            throw new InvalidWidgetManifestException($"widget '{manifestEntry.Id}' manifestFile is required");
        if (manifestEntry.BundleFiles == null || manifestEntry.BundleFiles.Count == 0)
            throw new InvalidWidgetManifestException($"widget '{manifestEntry.Id}' bundleFiles are required");
        if (string.IsNullOrWhiteSpace(manifestEntry.Checksum))
            throw new InvalidWidgetManifestException($"widget '{manifestEntry.Id}' checksum is required");
    }

    private static async Task<HttpResponseMessage> SendAuthorizedGetAsync(
        HttpClient client, string url, string repoUrl, string? token, CancellationToken cancellationToken, string? accept = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", Reeve.Infrastructure.Versioning.HostUserAgent.Value);
        if (accept is not null)
            request.Headers.Accept.ParseAdd(accept);
        RepositoryAuthorization.ApplyIfScoped(request, repoUrl, token);
        var response = await client.SendAsync(request, cancellationToken);
        RepositoryAuthorization.RefuseWithheldFailure(response, request, repoUrl, token);
        return response;
    }

    private static async Task<byte[]> ReadBytesWithLimitAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength.HasValue && content.Headers.ContentLength.Value > maxBytes)
            throw new InvalidWidgetManifestException($"widget file exceeds the maximum size of {maxBytes} bytes");

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var readBuffer = new byte[81920];

        while (true)
        {
            var read = await stream.ReadAsync(readBuffer.AsMemory(0, readBuffer.Length), cancellationToken);
            if (read == 0)
                break;

            if (buffer.Length + read > maxBytes)
                throw new InvalidWidgetManifestException($"widget file exceeds the maximum size of {maxBytes} bytes");

            buffer.Write(readBuffer, 0, read);
        }

        return buffer.ToArray();
    }

    private static WidgetRepositoryDto MapToDto(WidgetRepository repo)
    {
        return new WidgetRepositoryDto(
            repo.Id,
            repo.Name,
            repo.Url,
            repo.Branch,
            repo.Path,
            repo.RawUrlTemplate,
            repo.LastFetchedUtc,
            repo.LastCommitSha,
            repo.LastSyncStatus.ToString(),
            repo.LastSyncError,
            repo.Enabled,
            repo.TrustLevel.ToString(),
            repo.CreatedByUserId,
            repo.CreatedUtc,
            repo.CredentialId,
            repo.Provider.ToString())
        {
            OwnerIndexId = repo.OwnerIndexId,
        };
    }
}
