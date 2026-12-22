using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Providers;

namespace Reeve.Infrastructure.Plugins.Builds;

internal interface IRecordedRelease
{
    Task<byte[]> DownloadAsync(PluginBuildRef.Artifact artifact, CancellationToken cancellationToken);
}

internal sealed class RecordedRelease(
    ReeveDbContext db,
    IRepositoryCredentialStore credentials,
    GitHubPluginProvider gitHub,
    GitLabPluginProvider gitLab,
    IOciArtifactClient oci,
    IPluginArtifactStore store,
    IOptions<PluginsOptions> options,
    ILogger<RecordedRelease> logger) : IRecordedRelease
{
    public async Task<byte[]> DownloadAsync(PluginBuildRef.Artifact artifact, CancellationToken cancellationToken)
    {
        var repository = await db.PluginRepositories.AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == artifact.RepositoryId, cancellationToken).ConfigureAwait(false)
            ?? throw new PluginInstallFailedException(
                PluginRepositoryService.RepositoryNotFoundCode,
                "Object storage gave no usable copy, and the repository the plugin was installed from is not configured any more.");
        var release = await db.PluginRepositoryReleases.AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.RepositoryId == artifact.RepositoryId && candidate.Version == artifact.Version, cancellationToken).ConfigureAwait(false)
            ?? throw new PluginInstallFailedException(
                "release_not_found", $"Object storage gave no usable copy, and the repository '{repository.Slug}' does not list this version any more.");
        if (!PluginArtifactStore.TryNormalizeDigest(release.Sha256, out var digest) || !string.Equals(digest, artifact.ArtifactSha256, StringComparison.Ordinal))
        {
            throw new PluginInstallFailedException(
                PluginRepositoryService.InstalledDigestChangedReason,
                $"Object storage gave no usable copy, and the repository '{repository.Slug}' now names artifact {release.Sha256} for this version, not the installed {artifact.ArtifactSha256}.");
        }

        var token = repository.CredentialId is { } credentialId
            ? await credentials.GetTokenAsync(credentialId, cancellationToken).ConfigureAwait(false)
            : null;
        var downloader = new PluginArtifactDownloader(gitHub, gitLab, oci, store, options.Value, logger);
        if (repository.Provider == PluginRepositoryProvider.Oci)
        {
            return await downloader.PullLayerAsync(release.AssetDownloadUrl, digest, token, cancellationToken).ConfigureAwait(false);
        }

        var directory = Directory.CreateTempSubdirectory("reeve-plugin-download-");
        try
        {
            var path = Path.Combine(directory.FullName, "asset");
            await downloader.DownloadAndVerifyAsync(
                release.AssetDownloadUrl, path, digest, downloader.ResolveProvider(repository.Provider),
                PluginArtifactDownloader.TokenFor(repository, token), cancellationToken).ConfigureAwait(false);
            return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
