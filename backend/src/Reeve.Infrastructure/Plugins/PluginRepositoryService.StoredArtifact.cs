using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class PluginRepositoryService : IPluginStoredArtifactPopulator
{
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
            manifest = ParseManifest(installation.ArtifactManifestJson, logger);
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
            InstallLockKey(repositoryId, installation.PluginTypeId), cancellationToken);

        if (installLock is null)
        {
            LogPluginArtifactStoreInstallLock(logger, repositoryId, version);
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
        LogPluginArtifactStoreStoredCluster(logger, installation.PluginTypeId, version, digest);
        return true;
    }

    private byte[]? ReadLocalArtifact(Guid repositoryId, string version, string digest, ManifestDocument manifest, string manifestJson)
    {
        if (!PluginArtifactStore.TryNormalizeDigest(manifest.Sha256, out var manifestDigest)
            || !string.Equals(manifestDigest, digest, StringComparison.Ordinal))
        {
            return null;
        }

        var versionDirectory = Path.Combine(ResolvePluginsRoot(), repositoryId.ToString("D"), version);
        if (!TryEntryPathIn(manifestJson, versionDirectory, manifest.ModuleAssetName ?? string.Empty, out var path))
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
                && !TryEntryPathIn(manifestJson, stagingDir, manifest.ModuleAssetName ?? string.Empty, out entryPath))
                return null;
            var token = repo.CredentialId is Guid credentialId
                ? await credentialStore.GetTokenAsync(credentialId, cancellationToken)
                : null;

            if (repo.Provider == PluginRepositoryProvider.Oci)
            {
                return await DownloadOciTarAndExtractAsync(
                    release.AssetDownloadUrl, release.Sha256, token, stagingDir, entryPath, BuildEntries(manifest), cancellationToken);
            }

            await DownloadAndVerifyAsync(
                release.AssetDownloadUrl, entryPath, release.Sha256, ResolveProvider(repo.Provider),
                CredentialFor(repo, release.AssetDownloadUrl, token), cancellationToken);
            return await File.ReadAllBytesAsync(entryPath, cancellationToken);
        }
        finally
        {
            try { Directory.Delete(stagingDir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin artifact store: the install lock for repository {RepositoryId} version {Version} is held, so the cluster's copy waits for the next reconcile cycle.")]
    private static partial void LogPluginArtifactStoreInstallLock(ILogger logger, Guid repositoryId, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin artifact store: stored the cluster's copy of plugin '{PluginTypeId}' version {Version} ({Digest}), which its installation record named and no backend held.")]
    private static partial void LogPluginArtifactStoreStoredCluster(ILogger logger, string pluginTypeId, string version, string digest);
}
