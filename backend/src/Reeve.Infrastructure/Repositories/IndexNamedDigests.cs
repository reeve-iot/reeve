using Microsoft.EntityFrameworkCore;
using Reeve.Application.Repositories;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Repositories;

internal sealed class IndexNamedDigests
{
    public static readonly IndexNamedDigests None = new([]);

    private sealed record Listed(string Version, SemVer? Parsed, string? Digest);

    private readonly IReadOnlyList<Listed> listed;
    private readonly Listed? newest;

    private IndexNamedDigests(IReadOnlyList<Listed> listed)
    {
        this.listed = listed;
        newest = listed.Where(entry => entry.Parsed is not null).MaxBy(entry => entry.Parsed!.Value);
    }

    public static async Task<IndexNamedDigests> ForOciRepositoryAsync(
        ReeveDbContext db, Guid? ownerIndexId, string resourceType, string repository, CancellationToken cancellationToken)
    {
        if (ownerIndexId is not Guid indexId)
            return None;

        var entries = await db.ResourceIndexEntries
            .Where(e => e.IndexId == indexId && e.ResourceType == resourceType && e.Version != null && e.Ref != null)
            .Select(e => new { e.Ref, e.Version, e.Digest })
            .ToListAsync(cancellationToken);

        var listed = new List<Listed>();
        foreach (var entry in entries)
        {
            if (!OciReference.TryParse(entry.Ref, out var oci)
                || !string.Equals($"{oci.Registry}/{oci.Repository}", repository, StringComparison.OrdinalIgnoreCase))
                continue;

            var version = Canonical(entry.Version!);
            listed.Add(new Listed(
                version,
                SemVer.TryParse(version, out var parsed) ? parsed : null,
                string.IsNullOrWhiteSpace(entry.Digest) ? null : entry.Digest.Trim()));
        }

        return listed.Count == 0 ? None : new IndexNamedDigests(listed);
    }

    private static string Canonical(string version) => version.Trim().TrimStart('v', 'V');

    public string? NewestListed => newest?.Version;

    public string? ListingRefusal =>
        listed.FirstOrDefault(entry => entry.Parsed is null || entry.Version.Contains('+', StringComparison.Ordinal)) is { } untaggable
            ? $"The owning index lists version {untaggable.Version}, which no OCI tag can carry (it is not a semantic version or it holds build metadata); nothing is offered or pulled until the index lists a semantic version."
            : null;

    public bool IsNewestListed(string tag) => newest is not null && string.Equals(Canonical(tag), newest.Version, StringComparison.Ordinal);

    public bool Offers(string version) => WhyNotOffered(version) is null;

    public string? WhyNotOffered(string version)
    {
        if (newest?.Parsed is not SemVer newestVersion)
            return null;

        var canonical = Canonical(version);
        if (!SemVer.TryParse(canonical, out var parsed))
            return $"The owning index lists versions; the tag {version} is not one and is not offered.";
        if (parsed > newestVersion)
            return $"The owning index lists {newest.Version} as the newest version; {version} is not offered until the index lists it.";
        if (!listed.Any(entry => string.Equals(entry.Version, canonical, StringComparison.Ordinal))
            && listed.FirstOrDefault(entry => entry.Parsed is SemVer named && named.CompareTo(parsed) == 0) is { } aliased)
            return $"The owning index lists {aliased.Version}; the tag {version} names the same version under another spelling and is not offered.";
        return null;
    }

    public bool Contradicts(string version, string servedManifestDigest, out string namedDigest)
    {
        var canonical = Canonical(version);
        namedDigest = listed.FirstOrDefault(entry => entry.Digest is not null && string.Equals(entry.Version, canonical, StringComparison.Ordinal))?.Digest!;
        return namedDigest is not null && !string.Equals(namedDigest, servedManifestDigest, StringComparison.OrdinalIgnoreCase);
    }

    public string? Refusal(string version, string servedManifestDigest)
    {
        if (WhyNotOffered(version) is { } notOffered)
            return notOffered;
        return Contradicts(version, servedManifestDigest, out var named)
            ? $"The owning index names manifest {named} for {version}; the registry served {servedManifestDigest}."
            : null;
    }
}
