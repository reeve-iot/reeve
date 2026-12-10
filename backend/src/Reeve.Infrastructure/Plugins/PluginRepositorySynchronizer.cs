using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Persistence;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginRepositorySynchronizer(
    ReeveDbContext db,
    IAuditWriter auditWriter,
    IClusterMutexProvider lockProvider,
    ISystemClock clock,
    Reeve.Application.Repositories.IOciArtifactClient ociClient,
    Reeve.Application.Repositories.IRepositoryCredentialStore credentialStore,
    ILogger<PluginRepositoryService> logger,
    RejectedOciTagMemo rejectedOciTags,
    Reeve.Cluster.IReplicaPhase replicaPhase,
    PluginsOptions options,
    TimeProvider time,
    PluginArtifactDownloader downloader,
    PluginAutoUpdateProcessor autoUpdates)
{
    public async Task SyncWithLockAsync(Guid repositoryId, Guid? actorUserId, CancellationToken cancellationToken, bool waitForLock = false)
    {
        var lockKey = $"plugin-repo-sync:{repositoryId}";
        IClusterMutex? handle = null;
        try
        {
            handle = await lockProvider.TryAcquireAsync(lockKey, cancellationToken);
            var logged = false;
            while (handle == null && waitForLock)
            {
                if (replicaPhase.Current != Reeve.Cluster.ReplicaPhase.Serving)
                {
                    throw new PluginInstallFailedException(
                        PluginInstallFailedException.ReplicaNotServingReason,
                        "This replica is draining or fenced and cannot sync now. Try again.");
                }

                if (!logged)
                {
                    LogPluginSyncLockHeldWaiting(logger, lockKey);
                    logged = true;
                }

                await Task.Delay(PluginInstallLocks.InstallLockPollInterval, time, cancellationToken);
                handle = await lockProvider.TryAcquireAsync(lockKey, cancellationToken);
            }

            if (handle == null)
            {
                LogPluginSyncLockHeldSkipping(logger, lockKey);
                return;
            }

            await SyncInternalAsync(repositoryId, actorUserId, cancellationToken, handle.Lost);
            if (handle.Lost.IsCancellationRequested)
            {
                LogPluginSyncLockLost(logger, lockKey);
                if (waitForLock) PluginOperationAbandonedException.ThrowIfLost("saving the sync", handle.Lost);
                return;
            }

            await autoUpdates.ProcessAutoUpdateSubscriptionsAsync(repositoryId, cancellationToken, handle.Lost);
        }
        finally
        {
            if (handle != null)
            {
                await handle.DisposeAsync();
            }
        }
    }

    private async Task MarkIndexYankedReleasesAsync(PluginRepository repo, CancellationToken cancellationToken)
    {
        var yanks = await Reeve.Infrastructure.Repositories.PluginIndexYanks.ForRepositoryAsync(db, repo, cancellationToken);
        await db.PluginRepositoryReleases.Where(r => r.RepositoryId == repo.Id).LoadAsync(cancellationToken);
        foreach (var release in db.PluginRepositoryReleases.Local.Where(r => r.RepositoryId == repo.Id))
        {
            var previous = release.YankedByIndexId is Guid markedBy
                ? new Reeve.Infrastructure.Repositories.IndexYankMark(markedBy, release.YankedForAllVersions)
                : (Reeve.Infrastructure.Repositories.IndexYankMark?)null;
            var mark = yanks.MarkFor(release.Version, previous);
            release.SetIndexYank(mark?.IndexId, mark?.AllVersions ?? false);
        }
    }

    internal static bool IsHigherVersion(string candidate, string currentBest) =>
        AutoUpdateMatcher.TryParse(candidate, out var a) && AutoUpdateMatcher.TryParse(currentBest, out var b)
            ? AutoUpdateMatcher.Compare(a, b) > 0
            : string.CompareOrdinal(candidate, currentBest) > 0;

    public async Task SyncInternalAsync(
        Guid repositoryId, Guid? actorUserId, CancellationToken cancellationToken, CancellationToken syncLockLost = default)
    {
        var repo = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);
        if (repo == null)
        {
            logger.LogWarning("Plugin sync: repo {RepoId} disappeared mid-flight.", repositoryId);
            return;
        }

        var beforeCount = await db.PluginRepositoryReleases.CountAsync(r => r.RepositoryId == repo.Id, cancellationToken);
        var startedAt = clock.UtcNow;
        var addedReleases = new List<string>();
        var walkedDigests = new List<(string Tag, string Digest)>();
        var carried = UnsavedWork.Mark(db);

        try
        {
            var seenVersions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var indexRefusals = new List<string>();

            if (repo.Provider == PluginRepositoryProvider.Oci)
            {
                await SyncOciReleasesAsync(repo, seenVersions, addedReleases, indexRefusals, walkedDigests, syncLockLost, cancellationToken);
            }
            else
            {
                var provider = downloader.ResolveProvider(repo.Provider);
                var token = repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null;
                var releases = await provider.ListReleasesAsync(repo.Slug, token, cancellationToken);

                foreach (var release in releases)
                {
                    if (syncLockLost.IsCancellationRequested) break;

                    var version = release.Version;
                    if (string.IsNullOrWhiteSpace(version)) continue;

                    string manifestJson;
                    ManifestDocument manifest;
                    try
                    {
                        var manifestToken = PluginArtifactDownloader.CredentialFor(repo, release.ManifestAssetUrl, token);
                        manifestJson = await provider.DownloadManifestAsync(release.ManifestAssetUrl, manifestToken, cancellationToken);
                        PluginManifestSize.Refuse(manifestJson);
                        manifest = PluginReleaseManifest.ParseManifest(manifestJson, logger);
                        PluginReleaseManifest.RefuseDeclarationProblem(manifest);
                        PluginReleaseManifest.RefuseBuildsOutsideOci(manifest, repo.Provider);
                    }
                    catch (PluginInstallFailedException ex)
                    {
                        logger.LogWarning("Plugin sync: repo {Slug} release {Version} manifest invalid ({Reason}): {Detail} Skipping.", repo.Slug, version, ex.Reason, ex.Message);
                        continue;
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Plugin sync: repo {Slug} release {Version} manifest fetch failed; skipping.", repo.Slug, version);
                        continue;
                    }

                    var entryAssetName = manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Wasm
                        ? manifest.ModuleAssetName
                        : manifest.DllAssetName;
                    if (string.IsNullOrEmpty(entryAssetName))
                    {
                        logger.LogWarning(
                            "Plugin sync: repo {Slug} release {Version} loader '{Loader}' has no entry asset name; skipping.",
                            repo.Slug, version, manifest.Loader);
                        continue;
                    }

                    var assetUrl = provider.ResolveAssetUrl(repo.Slug, version, entryAssetName);
                    if (string.IsNullOrEmpty(assetUrl))
                    {
                        logger.LogWarning("Plugin sync: repo {Slug} release {Version} missing asset '{Name}'; skipping.", repo.Slug, version, entryAssetName);
                        continue;
                    }

                    var existing = await db.PluginRepositoryReleases
                        .FirstOrDefaultAsync(r => r.RepositoryId == repo.Id && r.Version == version, cancellationToken);

                    if (existing == null)
                    {
                        var entity = new PluginRepositoryRelease(
                            Guid.NewGuid(), repo.Id, version, release.ReleasedAtUtc, manifestJson,
                            assetUrl, manifest.Sha256, isYanked: false, clock.UtcNow);
                        db.PluginRepositoryReleases.Add(entity);
                        addedReleases.Add($"{repo.Slug}@{version}");
                    }
                    else if (!await KeepsInstalledReleaseAsync(repo, existing, manifestJson, manifest.Sha256, cancellationToken))
                    {
                        existing.Update(manifestJson, assetUrl, manifest.Sha256, release.ReleasedAtUtc, isYanked: false);
                    }

                    seenVersions.Add(version);
                    if (seenVersions.Count >= options.MaxReleasesPerRepo) break;
                }
            }

            if (syncLockLost.IsCancellationRequested)
            {
                carried.DiscardSince(db);
                LogPluginSyncRepoLockLost(logger, repo.Slug);
                return;
            }

            await MarkIndexYankedReleasesAsync(repo, cancellationToken);
            if (indexRefusals.Count > 0)
                repo.MarkSyncError(string.Join(" ", indexRefusals), clock.UtcNow);
            else
                repo.MarkSyncSuccess(clock.UtcNow);
            await db.SaveChangesAsync(cancellationToken);
            foreach (var (walkedTag, walkedDigest) in walkedDigests)
                rejectedOciTags.RememberWalked(repo.Slug, walkedTag, walkedDigest);

            var afterCount = await db.PluginRepositoryReleases.CountAsync(r => r.RepositoryId == repo.Id, cancellationToken);

            LogPluginSyncRepoSynced(logger, repo.Slug, (clock.UtcNow - startedAt).TotalMilliseconds, beforeCount, afterCount);

            if (addedReleases.Count > 0)
            {
                await auditWriter.WriteAsync(
                    new AuditEntry(actorUserId, "plugin.repository.synced", PluginRepositoryService.PluginRepositoryEntityType, repo.Id, new
                    {
                        repo.Slug,
                        added = addedReleases,
                    }),
                    cancellationToken);
            }
        }
        catch (Exception ex)
        {
            var cancelled = cancellationToken.IsCancellationRequested;
            if (syncLockLost.IsCancellationRequested)
            {
                carried.DiscardSince(db, repo);
                logger.LogWarning(ex, "Plugin sync: repo {Slug} failed after its lock was lost; nothing recorded.", repo.Slug);
                throw;
            }

            var reason = ex is PluginInstallFailedException pife ? pife.Reason
                : cancelled ? "sync_cancelled"
                : "sync_error";
            var message = cancelled
                ? "Sync did not finish: it was cancelled before the release walk completed. Any releases listed below may be incomplete."
                : ex.Message;

            if (cancelled)
                logger.LogWarning(ex, "Plugin sync: repo {Slug} was cancelled mid-walk.", repo.Slug);
            else
                logger.LogError(ex, "Plugin sync: repo {Slug} sync failed ({Reason}).", repo.Slug, reason);

            try
            {
                await MarkIndexYankedReleasesAsync(repo, CancellationToken.None);
            }
            catch (Exception yankEx)
            {
                logger.LogWarning(yankEx, "Plugin sync: repo {Slug} failed, and its index yanks could not be applied to the recorded releases.", repo.Slug);
            }

            try
            {
                repo.MarkSyncError(message, clock.UtcNow);
                await db.SaveChangesAsync(CancellationToken.None);

                await auditWriter.WriteAsync(
                    new AuditEntry(actorUserId, "plugin.repository.sync_failed", PluginRepositoryService.PluginRepositoryEntityType, repo.Id, new
                    {
                        repo.Slug,
                        reason,
                    }),
                    CancellationToken.None);
            }
            catch (Exception recordEx)
            {
                logger.LogError(recordEx, "Plugin sync: repo {Slug} failed AND the failure could not be recorded.", repo.Slug);
            }

            throw;
        }
    }

    internal async Task<bool> KeepsInstalledReleaseAsync(
        PluginRepository repo, PluginRepositoryRelease existing, string manifestJson, string sha256, CancellationToken cancellationToken)
    {
        var digest = sha256.Trim();
        if (digest.StartsWith(PluginArtifactDownloader.Sha256Prefix, StringComparison.OrdinalIgnoreCase)) digest = digest[PluginArtifactDownloader.Sha256Prefix.Length..];
        if (string.Equals(existing.Sha256, digest, StringComparison.OrdinalIgnoreCase)
            && System.Text.Json.Nodes.JsonNode.DeepEquals(
                System.Text.Json.Nodes.JsonNode.Parse(existing.ManifestJson), System.Text.Json.Nodes.JsonNode.Parse(manifestJson)))
            return false;

        var version = existing.Version;
        var installed = await db.PluginInstallations.AsNoTracking()
            .AnyAsync(installation => installation.RepositoryId == repo.Id && installation.InstalledVersion == version, cancellationToken);
        if (!installed)
        {
            var grants = await db.PluginGrants.AsNoTracking().Where(grant => grant.RepositoryId == repo.Id).ToListAsync(cancellationToken);
            installed = grants.Exists(grant => string.Equals(grant.InstalledVersion, version, StringComparison.Ordinal)
                || string.Equals(grant.PendingUpdateRestorePoint()?.ToVersion, version, StringComparison.Ordinal));
        }

        if (installed)
        {
            var level = RepublishedReleasesWarned.TryAdd((repo.Id, version, digest.ToLowerInvariant()), 0) ? LogLevel.Warning : LogLevel.Debug;
            LogRepublishedInstalledVersion(logger, level, repo.Slug, version);
        }

        return installed;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid RepositoryId, string Version, string Digest), byte>
        RepublishedReleasesWarned = new();

    private async Task SyncOciReleasesAsync(
        PluginRepository repo, HashSet<string> seenVersions, List<string> addedReleases, List<string> indexRefusals,
        List<(string Tag, string Digest)> walkedDigests,
        CancellationToken syncLockLost, CancellationToken cancellationToken)
    {
        var token = repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null;

        var tags = await ociClient.ListTagsAsync(repo.Slug, token, cancellationToken);
        var ordered = tags
            .Select(t => (Tag: t, Parsed: Reeve.PluginPackaging.SemVer.TryParse(t.TrimStart('v', 'V'), out var sv) ? sv : (Reeve.PluginPackaging.SemVer?)null))
            .OrderByDescending(x => x.Parsed.HasValue)
            .ThenByDescending(x => x.Parsed ?? default)
            .Select(x => x.Tag);

        var indexDigests = await Reeve.Infrastructure.Repositories.IndexNamedDigests.ForOciRepositoryAsync(db, repo.OwnerIndexId, "plugin", repo.Slug, cancellationToken);
        if (indexDigests.ListingRefusal is { } listingRefusal)
        {
            indexRefusals.Add(listingRefusal);
            return;
        }

        var invalidTags = new List<(string Tag, string Reason, string Detail)>();
        try
        {
            await WalkOciTagsAsync(repo, token, ordered, indexDigests, invalidTags, seenVersions, addedReleases, indexRefusals, walkedDigests, syncLockLost, cancellationToken);
            await WithdrawReleasesTheIndexDoesNotOfferAsync(repo, indexDigests, cancellationToken);
        }
        finally
        {
            LogInvalidOciTags(repo.Slug, invalidTags);
        }
    }

    private void LogInvalidOciTags(string slug, List<(string Tag, string Reason, string Detail)> invalidTags)
    {
        foreach (var group in invalidTags.GroupBy(item => item.Reason, StringComparer.Ordinal))
        {
            var tags = group.Select(item => item.Tag).ToArray();
            logger.LogWarning("Plugin OCI sync: repo {Slug} skipped {Count} tag(s) with an invalid manifest ({Reason}): {Tags}. {Detail}",
                slug, tags.Length, group.Key, string.Join(", ", tags), group.First().Detail);
        }
    }

    private async Task WalkOciTagsAsync(
        PluginRepository repo, string? token, IEnumerable<string> ordered, Reeve.Infrastructure.Repositories.IndexNamedDigests indexDigests,
        List<(string Tag, string Reason, string Detail)> invalidTags,
        HashSet<string> seenVersions, List<string> addedReleases, List<string> indexRefusals,
        List<(string Tag, string Digest)> walkedDigests,
        CancellationToken syncLockLost, CancellationToken cancellationToken)
    {
        foreach (var tag in ordered)
        {
            if (syncLockLost.IsCancellationRequested) break;

            var version = tag.TrimStart('v', 'V');
            var reference = $"{repo.Slug}:{tag}";

            if (indexDigests.WhyNotOffered(version) is { } notOffered)
            {
                LogPluginOciSyncTagNotOffered(logger, repo.Slug, tag, notOffered);
                continue;
            }

            if (rejectedOciTags.TryGetDigest(repo.Slug, tag, out var rejectedDigest))
            {
                var headDigest = await ociClient.ResolveManifestDigestAsync(reference, token, cancellationToken);
                if (string.Equals(headDigest, rejectedDigest, StringComparison.Ordinal))
                {
                    LogPluginOciSyncTagUnchangedSinceRejected(logger, repo.Slug, tag);
                    continue;
                }
            }

            if (rejectedOciTags.TryGetWalkedDigest(repo.Slug, tag, out var walkedDigest))
            {
                var headDigest = await ociClient.ResolveManifestDigestAsync(reference, token, cancellationToken);
                if (headDigest is not null && string.Equals(headDigest, walkedDigest, StringComparison.Ordinal)
                    && indexDigests.Refusal(version, headDigest) is null
                    && await db.PluginRepositoryReleases.AnyAsync(r => r.RepositoryId == repo.Id && r.Version == version, cancellationToken))
                {
                    LogPluginOciSyncTagUnchangedSinceLastWalk(logger, repo.Slug, tag);
                    seenVersions.Add(version);
                    if (seenVersions.Count >= options.MaxReleasesPerRepo) break;
                    continue;
                }

                rejectedOciTags.ForgetWalked(repo.Slug, tag);
            }

            Reeve.Application.Repositories.OciPluginDescriptor? descriptor = null;
            string manifestJson;
            ManifestDocument manifest;
            try
            {
                descriptor = await ociClient.GetPluginDescriptorAsync(reference, token, cancellationToken);
                if (indexDigests.Refusal(version, descriptor.ManifestDigest) is { } refusal)
                {
                    invalidTags.Add((tag, "index_digest_mismatch", refusal));
                    indexRefusals.Add(refusal);
                    await WithdrawReleaseAsync(repo, version, cancellationToken);
                    continue;
                }
                manifestJson = System.Text.Encoding.UTF8.GetString(descriptor.ConfigBlob);
                PluginManifestSize.Refuse(manifestJson);
                manifest = PluginReleaseManifest.ParseManifest(manifestJson, logger);
                PluginReleaseManifest.RefuseDeclarationProblem(manifest);
                rejectedOciTags.Forget(repo.Slug, tag);

                var layerDigest = descriptor.LayerDigest;
                var existing = await db.PluginRepositoryReleases
                    .FirstOrDefaultAsync(r => r.RepositoryId == repo.Id && r.Version == version, cancellationToken);
                if (existing == null)
                {
                    db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                        Guid.NewGuid(), repo.Id, version, clock.UtcNow, manifestJson,
                        reference, layerDigest, isYanked: false, clock.UtcNow));
                    addedReleases.Add($"{repo.Slug}@{version}");
                }
                else if (!await KeepsInstalledReleaseAsync(repo, existing, manifestJson, layerDigest, cancellationToken))
                {
                    existing.Update(manifestJson, reference, layerDigest, existing.ReleasedAtUtc, isYanked: false);
                }

                if (!string.IsNullOrEmpty(descriptor.ManifestDigest))
                    walkedDigests.Add((tag, descriptor.ManifestDigest));
            }
            catch (PluginInstallFailedException ex)
            {
                LogPluginOciSyncManifestInvalid(logger, repo.Slug, tag, ex.Reason, ex.Message);
                invalidTags.Add((tag, ex.Reason, ex.Message));
                if (!string.IsNullOrEmpty(descriptor?.ManifestDigest))
                    rejectedOciTags.Reject(repo.Slug, tag, descriptor.ManifestDigest);
                continue;
            }
            catch (Reeve.Application.Repositories.OciBlobTooLargeException ex)
            {
                LogPluginOciSyncManifestTooLarge(logger, repo.Slug, tag, ex.Message);
                invalidTags.Add((tag, "manifest_too_large", ex.Message));
                continue;
            }
            catch (Reeve.Application.Repositories.OciPullException ex)
            {
                logger.LogWarning("Plugin OCI sync: repo {Slug} tag {Tag} pull failed ({Msg}); skipping.", repo.Slug, tag, ex.Message);
                continue;
            }

            seenVersions.Add(version);
            if (seenVersions.Count >= options.MaxReleasesPerRepo) break;
        }
    }

    private async Task WithdrawReleasesTheIndexDoesNotOfferAsync(
        PluginRepository repo, Reeve.Infrastructure.Repositories.IndexNamedDigests indexDigests, CancellationToken cancellationToken)
    {
        if (indexDigests.NewestListed is null)
            return;

        var rows = await db.PluginRepositoryReleases.Where(r => r.RepositoryId == repo.Id).ToListAsync(cancellationToken);
        db.PluginRepositoryReleases.RemoveRange(rows.Where(r => !indexDigests.Offers(r.Version)));
    }

    private async Task WithdrawReleaseAsync(PluginRepository repo, string version, CancellationToken cancellationToken)
    {
        var existing = await db.PluginRepositoryReleases
            .FirstOrDefaultAsync(r => r.RepositoryId == repo.Id && r.Version == version, cancellationToken);
        if (existing is not null)
            db.PluginRepositoryReleases.Remove(existing);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin sync: another worker holds {LockKey}; waiting to run this pass after it.")]
    private static partial void LogPluginSyncLockHeldWaiting(ILogger logger, string lockKey);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin sync: another worker holds {LockKey}; skipping.")]
    private static partial void LogPluginSyncLockHeldSkipping(ILogger logger, string lockKey);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin sync: {LockKey} was lost; the next trigger redoes the pass.")]
    private static partial void LogPluginSyncLockLost(ILogger logger, string lockKey);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin sync: repo {Slug} stopped before saving its walk, its lock was lost.")]
    private static partial void LogPluginSyncRepoLockLost(ILogger logger, string slug);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin sync: repo {Slug} synced in {Ms}ms; releases {Before}→{After}.")]
    private static partial void LogPluginSyncRepoSynced(ILogger logger, string slug, double ms, int before, int after);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin OCI sync: repo {Slug} tag {Tag}: {Reason}")]
    private static partial void LogPluginOciSyncTagNotOffered(ILogger logger, string slug, string tag, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin OCI sync: repo {Slug} tag {Tag} unchanged since it was rejected; skipping.")]
    private static partial void LogPluginOciSyncTagUnchangedSinceRejected(ILogger logger, string slug, string tag);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin OCI sync: repo {Slug} tag {Tag} unchanged since the last walk; keeping its release.")]
    private static partial void LogPluginOciSyncTagUnchangedSinceLastWalk(ILogger logger, string slug, string tag);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin OCI sync: repo {Slug} tag {Tag} manifest invalid ({Reason}): {Detail} Skipping.")]
    private static partial void LogPluginOciSyncManifestInvalid(ILogger logger, string slug, string tag, string reason, string detail);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin OCI sync: repo {Slug} tag {Tag} manifest too large: {Detail} Skipping.")]
    private static partial void LogPluginOciSyncManifestTooLarge(ILogger logger, string slug, string tag, string detail);

    [LoggerMessage(Message = "Plugin sync: repo {Slug} republished installed version {Version} with different content; the release keeps the manifest and artifact it was installed with. Publish a new version to change it.")]
    private static partial void LogRepublishedInstalledVersion(ILogger logger, LogLevel level, string slug, string version);
}
