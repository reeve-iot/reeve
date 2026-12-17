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
        var walk = new SyncWalk { InstalledVersions = await InstalledVersionsOfAsync(repo, cancellationToken) };
        var carried = UnsavedWork.Mark(db);

        try
        {
            if (repo.Provider == PluginRepositoryProvider.Oci)
            {
                await SyncOciReleasesAsync(repo, walk, syncLockLost, cancellationToken);
            }
            else
            {
                await SyncProviderReleasesAsync(repo, walk, syncLockLost, cancellationToken);
            }

            if (syncLockLost.IsCancellationRequested)
            {
                carried.DiscardSince(db);
                LogPluginSyncRepoLockLost(logger, repo.Slug);
                return;
            }

            await RecordSyncAsync(repo, actorUserId, walk, beforeCount, startedAt, cancellationToken);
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

            await RecordSyncFailureAsync(repo, actorUserId, ex, cancelled);
            throw;
        }
    }

    private async Task RecordSyncAsync(
        PluginRepository repo, Guid? actorUserId, SyncWalk walk, int beforeCount, DateTimeOffset startedAt, CancellationToken cancellationToken)
    {
        await MarkIndexYankedReleasesAsync(repo, cancellationToken);
        if (walk.IndexRefusals.Count > 0)
            repo.MarkSyncError(string.Join(" ", walk.IndexRefusals), clock.UtcNow);
        else
            repo.MarkSyncSuccess(clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken);
        foreach (var (walkedTag, walkedDigest) in walk.WalkedDigests)
            rejectedOciTags.RememberWalked(repo.Slug, walkedTag, walkedDigest);

        var afterCount = await db.PluginRepositoryReleases.CountAsync(r => r.RepositoryId == repo.Id, cancellationToken);

        LogPluginSyncRepoSynced(logger, repo.Slug, (clock.UtcNow - startedAt).TotalMilliseconds, beforeCount, afterCount);

        if (walk.AddedReleases.Count > 0)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.repository.synced", PluginRepositoryService.PluginRepositoryEntityType, repo.Id, new
                {
                    repo.Slug,
                    added = walk.AddedReleases,
                }),
                cancellationToken);
        }
    }

    private async Task RecordSyncFailureAsync(PluginRepository repo, Guid? actorUserId, Exception ex, bool cancelled)
    {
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
    }

    private async Task SyncProviderReleasesAsync(
        PluginRepository repo, SyncWalk walk, CancellationToken syncLockLost, CancellationToken cancellationToken)
    {
        var provider = downloader.ResolveProvider(repo.Provider);
        var token = PluginArtifactDownloader.TokenFor(
            repo, repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null);
        var releases = await provider.ListReleasesAsync(repo.Slug, token, cancellationToken);
        walk.NewestVersion = NewestOf(releases.Select(release => release.Version));

        foreach (var release in releases)
        {
            if (syncLockLost.IsCancellationRequested) break;

            var version = release.Version;
            if (string.IsNullOrWhiteSpace(version)) continue;

            if (!await TryRecordProviderReleaseAsync(repo, provider, token, release, walk, cancellationToken)) continue;

            if (walk.See(version, options.MaxReleasesPerRepo)) break;
        }
    }

    private async Task<bool> TryRecordProviderReleaseAsync(
        PluginRepository repo, Reeve.Application.Plugins.Providers.IPluginProvider provider, Reeve.Application.Repositories.RepositoryToken? token, Reeve.Application.Plugins.Providers.ProviderRelease release, SyncWalk walk,
        CancellationToken cancellationToken)
    {
        var version = release.Version;
        if (await FetchProviderManifestAsync(repo, provider, token, release, walk, cancellationToken) is not var (manifestJson, manifest))
            return false;

        var entryAssetName = manifest.DllAssetName;
        if (string.IsNullOrEmpty(entryAssetName))
        {
            logger.LogWarning(
                "Plugin sync: repo {Slug} release {Version} has no entry asset name; skipping.",
                repo.Slug, version);
            return false;
        }

        var assetUrl = provider.ResolveAssetUrl(repo.Slug, version, entryAssetName);
        if (string.IsNullOrEmpty(assetUrl))
        {
            logger.LogWarning("Plugin sync: repo {Slug} release {Version} missing asset '{Name}'; skipping.", repo.Slug, version, entryAssetName);
            return false;
        }

        var existing = await db.PluginRepositoryReleases
            .FirstOrDefaultAsync(r => r.RepositoryId == repo.Id && r.Version == version, cancellationToken);

        if (existing == null)
        {
            var entity = new PluginRepositoryRelease(
                Guid.NewGuid(), repo.Id, version, release.ReleasedAtUtc, manifestJson,
                assetUrl, manifest.Sha256, isYanked: false, clock.UtcNow);
            db.PluginRepositoryReleases.Add(entity);
            walk.AddedReleases.Add($"{repo.Slug}@{version}");
        }
        else if (!await KeepsInstalledReleaseAsync(repo, existing, manifestJson, manifest.Sha256, cancellationToken))
        {
            existing.Update(manifestJson, assetUrl, manifest.Sha256, release.ReleasedAtUtc, isYanked: false);
        }

        return true;
    }

    private async Task<(string ManifestJson, ManifestDocument Manifest)?> FetchProviderManifestAsync(
        PluginRepository repo, Reeve.Application.Plugins.Providers.IPluginProvider provider, Reeve.Application.Repositories.RepositoryToken? token, Reeve.Application.Plugins.Providers.ProviderRelease release,
        SyncWalk walk, CancellationToken cancellationToken)
    {
        try
        {
            var manifestJson = await provider.DownloadManifestAsync(release.ManifestAssetUrl, token, cancellationToken);
            PluginManifestSize.Refuse(manifestJson);
            var manifest = PluginReleaseManifest.ParseManifest(manifestJson, logger);
            PluginReleaseManifest.RefuseDeclarationProblem(manifest);
            PluginReleaseManifest.RefuseBuildsOutsideOci(manifest, repo.Provider);
            return (manifestJson, manifest);
        }
        catch (PluginInstallFailedException ex)
        {
            logger.Log(
                walk.ShouldWarnAbout(ex.Reason, release.Version) ? LogLevel.Warning : LogLevel.Debug,
                "Plugin sync: repo {Slug} release {Version} manifest invalid ({Reason}): {Detail} Skipping.", repo.Slug, release.Version, ex.Reason, ex.Message);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Plugin sync: repo {Slug} release {Version} manifest fetch failed; skipping.", repo.Slug, release.Version);
            return null;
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
        PluginRepository repo, SyncWalk walk, CancellationToken syncLockLost, CancellationToken cancellationToken)
    {
        var token = repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null;

        var tags = await ociClient.ListTagsAsync(repo.Slug, token, cancellationToken);
        var ordered = tags
            .Select(t => (Tag: t, Parsed: Reeve.PluginPackaging.SemVer.TryParse(t.TrimStart('v', 'V'), out var sv) ? sv : (Reeve.PluginPackaging.SemVer?)null))
            .OrderByDescending(x => x.Parsed.HasValue)
            .ThenByDescending(x => x.Parsed ?? default)
            .Select(x => x.Tag)
            .ToList();
        walk.NewestVersion = NewestOf(tags);

        var indexDigests = await Reeve.Infrastructure.Repositories.IndexNamedDigests.ForOciRepositoryAsync(db, repo.OwnerIndexId, "plugin", repo.Slug, cancellationToken);
        if (indexDigests.ListingRefusal is { } listingRefusal)
        {
            walk.IndexRefusals.Add(listingRefusal);
            return;
        }

        try
        {
            await WalkOciTagsAsync(new OciTagWalk(repo, token, indexDigests, walk), ordered, syncLockLost, cancellationToken);
            await WithdrawReleasesTheIndexDoesNotOfferAsync(repo, indexDigests, cancellationToken);
        }
        finally
        {
            LogInvalidOciTags(repo.Slug, walk);
        }
    }

    private void LogInvalidOciTags(string slug, SyncWalk walk)
    {
        foreach (var group in walk.InvalidTags.GroupBy(item => item.Reason, StringComparer.Ordinal))
        {
            var detail = group.First().Detail;
            var affected = group.Where(item => walk.ShouldWarnAbout(group.Key, item.Tag)).Select(item => item.Tag).ToArray();
            var others = group.Select(item => item.Tag).Except(affected, StringComparer.Ordinal).ToArray();
            if (affected.Length > 0)
                logger.LogWarning("Plugin OCI sync: repo {Slug} skipped {Count} tag(s) with an invalid manifest ({Reason}): {Tags}. {Detail}",
                    slug, affected.Length, group.Key, string.Join(", ", affected), detail);
            if (others.Length > 0)
                logger.LogDebug("Plugin OCI sync: repo {Slug} skipped {Count} older tag(s) with an invalid manifest ({Reason}) that no installed or newest release depends on: {Tags}. {Detail}",
                    slug, others.Length, group.Key, string.Join(", ", others), detail);
        }
    }

    private async Task WalkOciTagsAsync(
        OciTagWalk oci, IEnumerable<string> ordered, CancellationToken syncLockLost, CancellationToken cancellationToken)
    {
        foreach (var tag in ordered)
        {
            if (syncLockLost.IsCancellationRequested) break;

            var version = tag.TrimStart('v', 'V');
            if (!await WalkOciTagAsync(oci, tag, version, cancellationToken)) continue;

            if (oci.Walk.See(version, options.MaxReleasesPerRepo)) break;
        }
    }

    private async Task<bool> WalkOciTagAsync(OciTagWalk oci, string tag, string version, CancellationToken cancellationToken)
    {
        var repo = oci.Repo;
        var reference = $"{repo.Slug}:{tag}";

        if (oci.IndexDigests.WhyNotOffered(version) is { } notOffered)
        {
            LogPluginOciSyncTagNotOffered(logger, repo.Slug, tag, notOffered);
            return false;
        }

        if (await UnchangedSinceRejectedAsync(oci, tag, reference, cancellationToken))
        {
            LogPluginOciSyncTagUnchangedSinceRejected(logger, repo.Slug, tag);
            return false;
        }

        if (await UnchangedSinceLastWalkAsync(oci, tag, version, reference, cancellationToken))
        {
            LogPluginOciSyncTagUnchangedSinceLastWalk(logger, repo.Slug, tag);
            return true;
        }

        return await RecordOciTagAsync(oci, tag, version, reference, cancellationToken);
    }

    private async Task<bool> UnchangedSinceRejectedAsync(OciTagWalk oci, string tag, string reference, CancellationToken cancellationToken)
    {
        if (!rejectedOciTags.TryGetDigest(oci.Repo.Slug, tag, out var rejectedDigest))
            return false;

        var headDigest = await ociClient.ResolveManifestDigestAsync(reference, oci.Token, cancellationToken);
        return string.Equals(headDigest, rejectedDigest, StringComparison.Ordinal);
    }

    private async Task<bool> UnchangedSinceLastWalkAsync(
        OciTagWalk oci, string tag, string version, string reference, CancellationToken cancellationToken)
    {
        var repo = oci.Repo;
        if (!rejectedOciTags.TryGetWalkedDigest(repo.Slug, tag, out var walkedDigest))
            return false;

        var headDigest = await ociClient.ResolveManifestDigestAsync(reference, oci.Token, cancellationToken);
        if (headDigest is not null && string.Equals(headDigest, walkedDigest, StringComparison.Ordinal)
            && oci.IndexDigests.Refusal(version, headDigest) is null
            && await db.PluginRepositoryReleases.AnyAsync(r => r.RepositoryId == repo.Id && r.Version == version, cancellationToken))
            return true;

        rejectedOciTags.ForgetWalked(repo.Slug, tag);
        return false;
    }

    private async Task<HashSet<string>> InstalledVersionsOfAsync(PluginRepository repo, CancellationToken cancellationToken)
    {
        var installations = await db.PluginInstallations.AsNoTracking()
            .Where(installation => installation.RepositoryId == repo.Id)
            .Select(installation => installation.InstalledVersion)
            .ToListAsync(cancellationToken);
        var grants = await db.PluginGrants.AsNoTracking().Where(grant => grant.RepositoryId == repo.Id).ToListAsync(cancellationToken);
        return installations
            .Concat(grants.Select(grant => grant.InstalledVersion))
            .Concat(grants.Select(grant => grant.PendingUpdateRestorePoint()?.ToVersion))
            .Where(version => !string.IsNullOrWhiteSpace(version))
            .Select(version => SyncWalk.Normalized(version!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string? NewestOf(IEnumerable<string> versions) =>
        versions
            .Where(version => !string.IsNullOrWhiteSpace(version))
            .Select(version => (Version: version, Parsed: Reeve.PluginPackaging.SemVer.TryParse(SyncWalk.Normalized(version), out var parsed) ? parsed : (Reeve.PluginPackaging.SemVer?)null))
            .Where(item => item.Parsed.HasValue)
            .OrderByDescending(item => item.Parsed!.Value)
            .Select(item => SyncWalk.Normalized(item.Version))
            .FirstOrDefault();

    private async Task<bool> RecordOciTagAsync(
        OciTagWalk oci, string tag, string version, string reference, CancellationToken cancellationToken)
    {
        var (repo, walk) = (oci.Repo, oci.Walk);
        Reeve.Application.Repositories.OciPluginDescriptor? descriptor = null;
        try
        {
            descriptor = await ociClient.GetPluginDescriptorAsync(reference, oci.Token, cancellationToken);
            if (oci.IndexDigests.Refusal(version, descriptor.ManifestDigest) is { } refusal)
            {
                walk.InvalidTags.Add((tag, "index_digest_mismatch", refusal));
                walk.IndexRefusals.Add(refusal);
                await WithdrawReleaseAsync(repo, version, cancellationToken);
                return false;
            }
            var manifestJson = System.Text.Encoding.UTF8.GetString(descriptor.ConfigBlob);
            PluginManifestSize.Refuse(manifestJson);
            var manifest = PluginReleaseManifest.ParseManifest(manifestJson, logger);
            PluginReleaseManifest.RefuseDeclarationProblem(manifest);
            rejectedOciTags.Forget(repo.Slug, tag);

            await UpsertOciReleaseAsync(repo, version, reference, manifestJson, descriptor.LayerDigest, walk, cancellationToken);

            if (!string.IsNullOrEmpty(descriptor.ManifestDigest))
                walk.WalkedDigests.Add((tag, descriptor.ManifestDigest));
            return true;
        }
        catch (PluginInstallFailedException ex)
        {
            LogPluginOciSyncManifestInvalid(logger, repo.Slug, tag, ex.Reason, ex.Message);
            walk.InvalidTags.Add((tag, ex.Reason, ex.Message));
            if (!string.IsNullOrEmpty(descriptor?.ManifestDigest))
                rejectedOciTags.Reject(repo.Slug, tag, descriptor.ManifestDigest);
            return false;
        }
        catch (Reeve.Application.Repositories.OciBlobTooLargeException ex)
        {
            LogPluginOciSyncManifestTooLarge(logger, repo.Slug, tag, ex.Message);
            walk.InvalidTags.Add((tag, "manifest_too_large", ex.Message));
            return false;
        }
        catch (Reeve.Application.Repositories.OciPullException ex)
        {
            logger.LogWarning("Plugin OCI sync: repo {Slug} tag {Tag} pull failed ({Msg}); skipping.", repo.Slug, tag, ex.Message);
            return false;
        }
    }

    private async Task UpsertOciReleaseAsync(
        PluginRepository repo, string version, string reference, string manifestJson, string layerDigest, SyncWalk walk,
        CancellationToken cancellationToken)
    {
        var existing = await db.PluginRepositoryReleases
            .FirstOrDefaultAsync(r => r.RepositoryId == repo.Id && r.Version == version, cancellationToken);
        if (existing == null)
        {
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repo.Id, version, clock.UtcNow, manifestJson,
                reference, layerDigest, isYanked: false, clock.UtcNow));
            walk.AddedReleases.Add($"{repo.Slug}@{version}");
        }
        else if (!await KeepsInstalledReleaseAsync(repo, existing, manifestJson, layerDigest, cancellationToken))
        {
            existing.Update(manifestJson, reference, layerDigest, existing.ReleasedAtUtc, isYanked: false);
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

    private sealed class SyncWalk
    {
        public HashSet<string> SeenVersions { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> AddedReleases { get; } = [];

        public List<string> IndexRefusals { get; } = [];

        public List<(string Tag, string Digest)> WalkedDigests { get; } = [];

        public List<(string Tag, string Reason, string Detail)> InvalidTags { get; } = [];

        public HashSet<string> InstalledVersions { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        public string? NewestVersion { get; set; }

        public static string Normalized(string version) => version.Trim().TrimStart('v', 'V');

        public bool ShouldWarnAbout(string reason, string version)
        {
            if (reason != Reeve.Application.Versioning.PluginManifestEra.SignatureRetiredCode) return true;
            var normalized = Normalized(version);
            return InstalledVersions.Contains(normalized) || string.Equals(normalized, NewestVersion, StringComparison.OrdinalIgnoreCase);
        }

        public bool See(string version, int maxReleases)
        {
            SeenVersions.Add(version);
            return SeenVersions.Count >= maxReleases;
        }
    }

    private sealed record OciTagWalk(
        PluginRepository Repo, string? Token, Reeve.Infrastructure.Repositories.IndexNamedDigests IndexDigests, SyncWalk Walk);
}
