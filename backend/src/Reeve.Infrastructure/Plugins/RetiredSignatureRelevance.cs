using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal static class RetiredSignatureRelevance
{
    public static string Normalized(string version) => version.Trim().TrimStart('v', 'V');

    public static async Task<HashSet<string>> InstalledVersionsAsync(ReeveDbContext db, Guid repositoryId, CancellationToken cancellationToken)
    {
        var operations = await db.PluginOperations.AsNoTracking()
            .Where(operation => operation.FinishedUtc == null && operation.RepositoryId == repositoryId)
            .Select(operation => operation.ToVersion)
            .ToListAsync(cancellationToken);
        var installations = await db.PluginInstallations.AsNoTracking()
            .Where(installation => installation.RepositoryId == repositoryId)
            .Select(installation => installation.InstalledVersion)
            .ToListAsync(cancellationToken);
        var grants = await db.PluginGrants.AsNoTracking().Where(grant => grant.RepositoryId == repositoryId).ToListAsync(cancellationToken);
        return installations
            .Concat(grants.Select(grant => grant.InstalledVersion))
            .Concat(operations)
            .Where(version => !string.IsNullOrWhiteSpace(version))
            .Select(version => Normalized(version!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static string? NewestOf(IEnumerable<string> offeredVersions)
    {
        var parsed = offeredVersions
            .Where(version => !string.IsNullOrWhiteSpace(version))
            .Select(version => (Version: Normalized(version), Parsed: AutoUpdateMatcher.TryParse(version, out var semVer) ? semVer : (AutoUpdateMatcher.SemVer?)null))
            .Where(item => item.Parsed.HasValue)
            .Select(item => (item.Version, Parsed: item.Parsed!.Value))
            .ToList();
        var pool = parsed.Any(item => string.IsNullOrEmpty(item.Parsed.Prerelease))
            ? parsed.Where(item => string.IsNullOrEmpty(item.Parsed.Prerelease)).ToList()
            : parsed;
        return pool.Count == 0
            ? null
            : pool.Aggregate((best, next) => AutoUpdateMatcher.Compare(next.Parsed, best.Parsed) > 0 ? next : best).Version;
    }

    public static bool Matters(string version, IReadOnlySet<string> installedVersions, string? newestVersion)
    {
        var normalized = Normalized(version);
        return installedVersions.Contains(normalized) || string.Equals(normalized, newestVersion, StringComparison.OrdinalIgnoreCase);
    }
}
