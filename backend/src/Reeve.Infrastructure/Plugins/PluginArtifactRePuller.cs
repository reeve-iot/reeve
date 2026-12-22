using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginArtifactRePuller(
    ReeveDbContext db,
    ITrustedKeysSource trustedKeysSource,
    Reeve.Application.Repositories.IRepositoryCredentialStore credentialStore,
    ILogger<PluginRepositoryService> logger,
    IPluginArtifactStore artifactStore,
    PluginsOptions options,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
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
        var targetDir = Path.Combine(PluginInstalledArtifacts.ResolveInstallRoot(options), repositoryId.ToString("D"), version);
        var targetPath = manifest.Builds is null ? PluginEntryPath.In(release.ManifestJson, targetDir, hostRuntime) : targetDir;

        if (IsPresentOnDisk(manifest, targetDir, targetPath, installation?.ArtifactSha256, installation?.ArtifactManifestJson))
            return targetDir;

        RefuseChangedDigest(repo, release, version, installation);

        using var staging = PluginLayerStaging.Create(PluginLayerStaging.ResolveRoot(options));
        var stagedPath = manifest.Builds is null ? Path.Combine(staging.Directory, Path.GetFileName(targetPath)) : staging.Directory;

        var ociLayerBlob = await DownloadAsync(repo, release, manifest, staging, stagedPath, cancellationToken);

        var candidates = PluginSigningKeyResolver.ResolveForRepository(repo, await trustedKeysSource.ReadAsync(cancellationToken));
        PluginArtifactVerification.VerifyStagedArtifact(manifest, release.ManifestJson, staging.Directory, stagedPath, candidates);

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
        var token = PluginArtifactDownloader.TokenFor(
            repo, repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null);
        await downloader.DownloadAndVerifyAsync(release.AssetDownloadUrl, stagedPath, release.Sha256, provider, token, cancellationToken);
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

        var targetDir = Path.Combine(PluginInstalledArtifacts.ResolveInstallRoot(options), repositoryId.ToString("D"), version);
        var targetPath = manifest.Builds is null ? PluginEntryPath.In(installation.ArtifactManifestJson, targetDir, hostRuntime) : targetDir;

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
}
