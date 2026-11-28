using Reeve.Application.Versioning;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginReleaseOrdering
{
    public static IReadOnlyList<PluginRepositoryRelease> OrderBySemverDesc(IEnumerable<PluginRepositoryRelease> releases)
        => releases
            .Select(r => (Release: r, Parsed: SemVer.TryParse(r.Version, out var v) ? v : (SemVer?)null))
            .OrderByDescending(x => x.Parsed.HasValue)
            .ThenByDescending(x => x.Parsed ?? default)
            .ThenByDescending(x => x.Release.ReleasedAtUtc)
            .ThenByDescending(x => x.Release.Version, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Release)
            .ToList();

    public static IReadOnlyList<PluginRepositoryRelease> OrderStableFirst(IEnumerable<PluginRepositoryRelease> releases)
    {
        var ordered = OrderBySemverDesc(releases);
        return ordered.Where(IsStable).Concat(ordered.Where(r => !IsStable(r))).ToList();
    }

    public static PluginRepositoryRelease? PickLatest(IEnumerable<PluginRepositoryRelease> releases)
        => OrderStableFirst(releases).FirstOrDefault();

    private static bool IsStable(PluginRepositoryRelease release)
        => SemVer.TryParse(release.Version, out var version) && version.Prerelease is null;
}
