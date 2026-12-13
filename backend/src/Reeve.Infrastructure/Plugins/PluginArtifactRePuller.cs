using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Persistence;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginArtifactRePuller(
    ReeveDbContext db,
    ITrustedKeysSource trustedKeysSource,
    IClusterMutexProvider lockProvider,
    Reeve.Application.Repositories.IRepositoryCredentialStore credentialStore,
    ILogger<PluginRepositoryService> logger,
    IPluginArtifactStore artifactStore,
    PluginsOptions options,
    InstalledSignatureRevalidation signatureRevalidation,
    PluginArtifactDownloader downloader)
{
    public async Task<string> EnsureArtifactPresentAsync(Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        var repo = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);

        var installation = await ReadArtifactRecordAsync(repositoryId, version, cancellationToken);
        PluginReleaseManifest.RefuseSignatureRetired(installation?.ArtifactManifestJson);
        if (installation is not null
            && await TryEnsureFromObjectStorageAsync(repositoryId, version, repo, installation, cancellationToken) is { } storedDir)
        {
            return storedDir;
        }

        if (repo is null)
            throw new PluginInstallFailedException(PluginRepositoryService.RepositoryNotFoundCode, $"Plugin repository '{repositoryId}' was not found.");
        var release = await db.PluginRepositoryReleases
            .FirstOrDefaultAsync(r => r.RepositoryId == repositoryId && r.Version == version, cancellationToken)
            ?? throw new PluginInstallFailedException("release_not_found", $"Release '{version}' not found for repository '{repo.Slug}'.");

        var manifest = PluginReleaseManifest.ParseManifest(release.ManifestJson, logger);
        var isWasm = manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Wasm;
        var entryAssetName = isWasm ? manifest.ModuleAssetName! : manifest.DllAssetName!;
        var targetDir = Path.Combine(PluginInstalledArtifacts.ResolveInstallRoot(options), repositoryId.ToString("D"), version);
        var targetPath = manifest.Builds is null ? signatureRevalidation.EntryPathIn(release.ManifestJson, targetDir, entryAssetName) : targetDir;

        if (IsPresentOnDisk(manifest, targetDir, targetPath, installation?.ArtifactSha256, installation?.ArtifactManifestJson))
            return targetDir;

        RefuseChangedDigest(repo, release, version, installation);

        using var staging = PluginLayerStaging.Create(PluginLayerStaging.ResolveRoot(options));
        var stagedPath = manifest.Builds is null ? Path.Combine(staging.Directory, Path.GetFileName(targetPath)) : staging.Directory;

        var ociLayerBlob = await DownloadAsync(repo, release, manifest, staging, stagedPath, cancellationToken);

        var candidates = PluginSigningKeyResolver.ResolveForRepository(repo, await trustedKeysSource.ReadAsync(cancellationToken));
        PluginArtifactVerification.VerifyStagedArtifact(manifest, release.ManifestJson, staging.Directory, stagedPath, candidates);
        VerifyRePulledSignatureOrThrow(
            stagedPath,
            isWasm,
            release.ManifestJson,
            Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(release.ManifestJson).Signature,
            manifest.SignedBy,
            candidates,
            options.RequireSignatureWasm);

        await File.WriteAllTextAsync(
            Path.Combine(staging.Directory, InstalledPluginManifest.FileName), release.ManifestJson, cancellationToken);
        await PluginArtifactDigestMarker.WriteAsync(staging.Directory, release.Sha256, cancellationToken);
        staging.Promote(targetDir);
        PluginInstalledArtifacts.TrySetRestrictivePosixPermissions(targetDir, logger);

        await TryRepopulateStoredArtifactAsync(release, targetPath, ociLayerBlob, cancellationToken);
        return targetDir;
    }

    private void RefuseChangedDigest(
        PluginRepository repo, PluginRepositoryRelease release, string version, PluginInstallation? installation)
    {
        if (installation is not { ArtifactSha256: { Length: > 0 } installedDigest }
            || string.Equals(installedDigest, release.Sha256, StringComparison.OrdinalIgnoreCase))
            return;

        logger.LogError(
            "Plugin re-pull: repository {Slug} now serves digest {ServedDigest} for version {Version}, but this version was installed as {InstalledDigest}; this replica does not pull it and keeps only the files it already holds, if any; install the version again to replace them.",
            repo.Slug, release.Sha256, version, installedDigest);
        throw new PluginInstallFailedException(PluginRepositoryService.InstalledDigestChangedReason,
            $"Release '{version}' of '{repo.Slug}' now names artifact {release.Sha256}, not the {installedDigest} that was installed. "
            + "The replica does not pull different bytes under an installed version; install the version again to accept them.");
    }

    private async Task<byte[]?> DownloadAsync(
        PluginRepository repo, PluginRepositoryRelease release, ManifestDocument manifest, PluginLayerStaging staging, string stagedPath,
        CancellationToken cancellationToken)
    {
        if (repo.Provider == PluginRepositoryProvider.Oci)
        {
            var ociToken = repo.CredentialId is Guid ociCredId ? await credentialStore.GetTokenAsync(ociCredId, cancellationToken) : null;
            return await downloader.DownloadOciTarAndExtractAsync(release.AssetDownloadUrl, release.Sha256, ociToken, staging.Directory, stagedPath, PluginReleaseManifest.BuildEntries(manifest), cancellationToken);
        }

        var provider = downloader.ResolveProvider(repo.Provider);
        var token = repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null;
        var assetToken = PluginArtifactDownloader.CredentialFor(repo, release.AssetDownloadUrl, token);
        await downloader.DownloadAndVerifyAsync(release.AssetDownloadUrl, stagedPath, release.Sha256, provider, assetToken, cancellationToken);
        return null;
    }

    private static bool IsPresentOnDisk(
        ManifestDocument manifest, string targetDir, string targetPath, string? recordedDigest, string? recordedManifestJson) =>
        File.Exists(Path.Combine(targetDir, InstalledPluginManifest.FileName))
        && PluginArtifactDigestMarker.MatchesOrAdopt(targetDir, recordedDigest, recordedManifestJson)
        && (manifest.Builds is null
            ? File.Exists(targetPath)
            : PluginReleaseManifest.BuildEntries(manifest)!.All(entry => File.Exists(Path.Combine(targetDir, entry))));

    private async Task<PluginInstallation?> ReadArtifactRecordAsync(
        Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        var wanted = version?.Trim() ?? string.Empty;
        return await db.PluginInstallations
            .AsNoTracking()
            .Where(i => i.RepositoryId == repositoryId && i.InstalledVersion == wanted)
            .OrderByDescending(i => i.UpdatedAtUtc)
            .ThenBy(i => i.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<string?> TryEnsureFromObjectStorageAsync(
        Guid repositoryId, string version, PluginRepository? repo,
        PluginInstallation installation, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(installation.ArtifactSha256)
            || string.IsNullOrWhiteSpace(installation.ArtifactManifestJson))
            return null;

        ManifestDocument manifest;
        try
        {
            manifest = PluginReleaseManifest.ParseManifest(installation.ArtifactManifestJson, logger);
        }
        catch (PluginInstallFailedException ex)
        {
            logger.LogWarning(
                "Plugin artifact store: the manifest recorded for repository {RepositoryId} version {Version} is unusable ({Reason}); falling back to the repository. {Detail}",
                repositoryId, version, ex.Reason, ex.Message);
            return null;
        }

        var isWasm = manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Wasm;
        var entryAssetName = isWasm ? manifest.ModuleAssetName! : manifest.DllAssetName!;
        var targetDir = Path.Combine(PluginInstalledArtifacts.ResolveInstallRoot(options), repositoryId.ToString("D"), version);
        var targetPath = manifest.Builds is null ? signatureRevalidation.EntryPathIn(installation.ArtifactManifestJson, targetDir, entryAssetName) : targetDir;

        if (IsPresentOnDisk(manifest, targetDir, targetPath, installation.ArtifactSha256, installation.ArtifactManifestJson))
            return targetDir;

        byte[]? content;
        try
        {
            content = await artifactStore.GetAsync(installation.ArtifactSha256, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Plugin artifact store: reading the stored artifact for repository {RepositoryId} version {Version} failed; falling back to the repository.",
                repositoryId, version);
            return null;
        }

        if (content is null)
            return null;

        var actualDigest = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        if (!string.Equals(actualDigest, installation.ArtifactSha256, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "Plugin artifact store: the object stored for repository {RepositoryId} version {Version} hashes to {ActualDigest}, not the recorded {ExpectedDigest}; falling back to the repository.",
                repositoryId, version, actualDigest, installation.ArtifactSha256);
            return null;
        }

        using var staging = PluginLayerStaging.Create(PluginLayerStaging.ResolveRoot(options));
        var stagedPath = manifest.Builds is null ? Path.Combine(staging.Directory, Path.GetFileName(targetPath)) : staging.Directory;

        if (!await TryMaterializeStoredArtifactAsync(
                content, actualDigest, manifest, staging.Directory, stagedPath, cancellationToken))
            return null;

        var candidates = repo is null ? [] : PluginSigningKeyResolver.ResolveForRepository(repo, await trustedKeysSource.ReadAsync(cancellationToken));
        try
        {
            PluginArtifactVerification.VerifyStagedArtifact(manifest, installation.ArtifactManifestJson, staging.Directory, stagedPath, candidates);
        }
        catch (PluginInstallFailedException ex)
        {
            logger.LogWarning(
                "Plugin artifact store: the object stored for repository {RepositoryId} version {Version} fails the install checks ({Reason}); falling back to the repository. {Detail}",
                repositoryId, version, ex.Reason, ex.Message);
            return null;
        }

        if (repo is not null)
        {
            VerifyRePulledSignatureOrThrow(
                stagedPath,
                isWasm,
                installation.ArtifactManifestJson,
                Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(installation.ArtifactManifestJson).Signature,
                manifest.SignedBy,
                candidates,
                options.RequireSignatureWasm);
        }
        else
        {
            VerifyStoredArtifactVerdictOrThrow(stagedPath, isWasm, installation.SignatureStatus, options.RequireSignatureWasm, logger);
        }

        await File.WriteAllTextAsync(
            Path.Combine(staging.Directory, InstalledPluginManifest.FileName), installation.ArtifactManifestJson, cancellationToken);
        await PluginArtifactDigestMarker.WriteAsync(staging.Directory, installation.ArtifactSha256, cancellationToken);
        staging.Promote(targetDir);
        PluginInstalledArtifacts.TrySetRestrictivePosixPermissions(targetDir, logger);
        return targetDir;
    }

    private async Task<bool> TryMaterializeStoredArtifactAsync(
        byte[] content, string digest, ManifestDocument manifest, string targetDir, string targetPath,
        CancellationToken cancellationToken)
    {
        if (manifest.Builds is null && string.Equals(digest, manifest.Sha256, StringComparison.Ordinal))
        {
            await File.WriteAllBytesAsync(targetPath, content, cancellationToken);
            return true;
        }

        try
        {
            return PluginReleaseManifest.BuildEntries(manifest) is { } buildEntries
                ? await OciTarExtractor.ExtractAsync(content, targetDir, buildEntries, options.MaxAssetSizeBytes, cancellationToken)
                : await OciTarExtractor.ExtractAsync(content, targetDir, targetPath, options.MaxAssetSizeBytes, cancellationToken);
        }
        catch (OciTarExtractionException ex)
        {
            logger.LogWarning(ex, "Plugin artifact store: the stored artifact could not be extracted into '{TargetDir}'.", targetDir);
            return false;
        }
    }

    internal static void VerifyStoredArtifactVerdictOrThrow(
        string targetPath, bool isWasm, SignatureStatus recordedStatus, bool requireSignatureWasm, ILogger? logger = null)
    {
        if (!isWasm || !requireSignatureWasm || recordedStatus == SignatureStatus.Verified)
            return;

        PluginInstalledArtifacts.TryDelete(targetPath, logger ?? NullLogger.Instance);
        throw new PluginInstallFailedException(
            recordedStatus == SignatureStatus.VerificationFailed
                ? PluginRepositoryService.SignatureRequiredCode
                : "signature_" + PluginSignatureVerifier.KeyNotConfigured,
            $"The stored WASM artifact was recorded as {recordedStatus} when it was installed, and its repository no longer exists, "
            + "so no signing key can be resolved to verify it now. Plugins:RequireSignatureWasm is enabled.");
    }

    private async Task TryRepopulateStoredArtifactAsync(
        PluginRepositoryRelease release, string targetPath, byte[]? ociLayerBlob, CancellationToken cancellationToken)
    {
        try
        {
            await downloader.PutInstalledArtifactAsync(release, targetPath, ociLayerBlob, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Plugin artifact store: could not re-populate the cluster's copy of release {Version} ({Digest}); this replica keeps the artifact it re-pulled, and the next one re-pulls too.",
                release.Version, release.Sha256);
        }
    }

    internal static void VerifyRePulledSignatureOrThrow(
        string targetPath,
        bool isWasm,
        string manifestJson,
        string? manifestSignature,
        string? manifestSignedBy,
        IReadOnlyList<SigningKeyCandidate> candidates,
        bool requireSignatureWasm)
    {
        if (!isWasm || !requireSignatureWasm)
            return;

        var sigResult = PluginSignatureVerifier.Verify(
            targetPath,
            manifestJson,
            manifestSignature,
            manifestSignedBy,
            candidates);

        if (sigResult.Status != SignatureStatus.Verified)
        {
            PluginInstalledArtifacts.TryDelete(targetPath, NullLogger.Instance);
            var reason = sigResult.Reason ?? PluginRepositoryService.SignatureRequiredCode;
            throw new PluginInstallFailedException(
                PluginSignatureVerifier.JudgesArtifact(sigResult.Reason) ? PluginRepositoryService.SignatureRequiredCode : $"signature_{sigResult.Reason}",
                $"Re-pulled WASM artifact signature verification failed ({reason}). Plugins:RequireSignatureWasm is enabled.");
        }
    }

    public async Task<bool> TryPopulateStoredArtifactAsync(
        Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        var installation = await ReadArtifactRecordAsync(repositoryId, version, cancellationToken);
        if (installation is null
            || string.IsNullOrWhiteSpace(installation.ArtifactSha256)
            || string.IsNullOrWhiteSpace(installation.ArtifactManifestJson))
        {
            return false;
        }

        var digest = installation.ArtifactSha256;
        if (await artifactStore.GetLastWrittenUtcAsync(digest, cancellationToken) is not null)
        {
            return false;
        }

        ManifestDocument manifest;
        try
        {
            manifest = PluginReleaseManifest.ParseManifest(installation.ArtifactManifestJson, logger);
        }
        catch (PluginInstallFailedException ex)
        {
            logger.LogWarning(
                "Plugin artifact store: the manifest recorded for repository {RepositoryId} version {Version} is unusable ({Reason}), so the cluster cannot be given a copy of its artifact. {Detail}",
                repositoryId, version, ex.Reason, ex.Message);
            return false;
        }

        var content = ReadLocalArtifact(repositoryId, version, digest, manifest, installation.ArtifactManifestJson)
            ?? await DownloadArtifactForStoreAsync(repositoryId, version, digest, manifest, installation.ArtifactManifestJson, cancellationToken);
        if (content is null)
        {
            return false;
        }

        await using var installLock = await lockProvider.TryAcquireAsync(
            PluginInstallLocks.InstallLockKey(repositoryId, installation.PluginTypeId), cancellationToken);

        if (installLock is null)
        {
            LogArtifactStoreInstallLockHeld(logger, repositoryId, version);
            return false;
        }

        if (!await db.PluginInstallations.AnyAsync(i => i.ArtifactSha256 == digest, cancellationToken))
        {
            return false;
        }

        if (installLock.Lost.IsCancellationRequested)
        {
            return false;
        }

        await artifactStore.PutAsync(digest, content, cancellationToken);
        LogArtifactStoreStoredClusterCopy(logger, installation.PluginTypeId, version, digest);
        return true;
    }

    private byte[]? ReadLocalArtifact(Guid repositoryId, string version, string digest, ManifestDocument manifest, string manifestJson)
    {
        if (!PluginArtifactStore.TryNormalizeDigest(manifest.Sha256, out var manifestDigest)
            || !string.Equals(manifestDigest, digest, StringComparison.Ordinal))
        {
            return null;
        }

        var versionDirectory = Path.Combine(PluginInstalledArtifacts.ResolveInstallRoot(options), repositoryId.ToString("D"), version);
        if (!signatureRevalidation.TryEntryPathIn(manifestJson, versionDirectory, manifest.ModuleAssetName ?? string.Empty, out var path))
            return null;

        byte[] content;
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            content = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var actualDigest = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        return string.Equals(actualDigest, digest, StringComparison.Ordinal) ? content : null;
    }

    private async Task<byte[]?> DownloadArtifactForStoreAsync(
        Guid repositoryId, string version, string digest, ManifestDocument manifest, string manifestJson, CancellationToken cancellationToken)
    {
        var repo = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);
        if (repo is null)
        {
            return null;
        }

        var release = await db.PluginRepositoryReleases
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.RepositoryId == repositoryId && r.Version == version, cancellationToken);
        if (release is null)
        {
            return null;
        }

        if (!PluginArtifactStore.TryNormalizeDigest(release.Sha256, out var releaseDigest)
            || !string.Equals(releaseDigest, digest, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "Plugin artifact store: the release row for repository {RepositoryId} version {Version} names artifact {ReleaseDigest}, not the recorded {RecordDigest}, so the cluster is given no copy of it.",
                repositoryId, version, release.Sha256, digest);
            return null;
        }

        var stagingDir = Path.Combine(Path.GetTempPath(), "reeve-artifact-stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stagingDir);
            var entryPath = stagingDir;
            if (manifest.Builds is null
                && !signatureRevalidation.TryEntryPathIn(manifestJson, stagingDir, manifest.ModuleAssetName ?? string.Empty, out entryPath))
                return null;
            var token = repo.CredentialId is Guid credentialId
                ? await credentialStore.GetTokenAsync(credentialId, cancellationToken)
                : null;

            if (repo.Provider == PluginRepositoryProvider.Oci)
            {
                return await downloader.DownloadOciTarAndExtractAsync(
                    release.AssetDownloadUrl, release.Sha256, token, stagingDir, entryPath, PluginReleaseManifest.BuildEntries(manifest), cancellationToken);
            }

            await downloader.DownloadAndVerifyAsync(
                release.AssetDownloadUrl, entryPath, release.Sha256, downloader.ResolveProvider(repo.Provider),
                PluginArtifactDownloader.CredentialFor(repo, release.AssetDownloadUrl, token), cancellationToken);
            return await File.ReadAllBytesAsync(entryPath, cancellationToken);
        }
        finally
        {
            try { Directory.Delete(stagingDir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin artifact store: the install lock for repository {RepositoryId} version {Version} is held, so the cluster's copy waits for the next reconcile cycle.")]
    private static partial void LogArtifactStoreInstallLockHeld(ILogger logger, Guid repositoryId, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin artifact store: stored the cluster's copy of plugin '{PluginTypeId}' version {Version} ({Digest}), which its installation record named and no backend held.")]
    private static partial void LogArtifactStoreStoredClusterCopy(ILogger logger, string pluginTypeId, string version, string digest);
}
