using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Workloads;

public interface IPluginReleaseManifests
{
    Task<string?> ReadManifestJsonAsync(Guid repositoryId, string version, CancellationToken cancellationToken);
}

public sealed class EfPluginReleaseManifests(ReeveDbContext db) : IPluginReleaseManifests
{
    public Task<string?> ReadManifestJsonAsync(Guid repositoryId, string version, CancellationToken cancellationToken) =>
        db.PluginRepositoryReleases.AsNoTracking()
            .Where(release => release.RepositoryId == repositoryId && release.Version == version)
            .Select(release => release.ManifestJson)
            .FirstOrDefaultAsync(cancellationToken);
}
