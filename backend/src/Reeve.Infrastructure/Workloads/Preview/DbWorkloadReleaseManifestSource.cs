using Microsoft.EntityFrameworkCore;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions.Preview;

namespace Reeve.Infrastructure.Workloads.Preview;

public sealed class DbWorkloadReleaseManifestSource : IWorkloadReleaseManifestSource
{
    private readonly ReeveDbContext _db;

    public DbWorkloadReleaseManifestSource(ReeveDbContext db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async Task<WorkloadReleaseManifest?> TryGetAsync(Guid repositoryId, string version, CancellationToken cancellationToken = default)
    {
        if (repositoryId == Guid.Empty || string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var normalizedVersion = version.Trim();

        var release = await _db.PluginRepositoryReleases
            .AsNoTracking()
            .Where(r => r.RepositoryId == repositoryId && !r.IsYanked)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var match = release.FirstOrDefault(r => string.Equals(r.Version, normalizedVersion, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return null;
        }

        var repo = await _db.PluginRepositories
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken)
            .ConfigureAwait(false);

        return new WorkloadReleaseManifest
        {
            ManifestJson = match.ManifestJson,
            PluginArtifactRegistryHost = PluginArtifactRegistryHost(repo, match),
        };
    }

    private static string? PluginArtifactRegistryHost(PluginRepository? repo, PluginRepositoryRelease release)
    {
        if (repo is null || repo.Provider != PluginRepositoryProvider.Oci)
        {
            return null;
        }

        return OciReference.TryParse(release.AssetDownloadUrl, out var ociRef) ? ociRef.Host : null;
    }
}
