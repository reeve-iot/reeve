using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class InstalledSignatureRevalidation(
    ReeveDbContext db,
    ITrustedKeysSource trustedKeysSource,
    ILogger<PluginRepositoryService> logger,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
    PluginsOptions options)
{
    internal bool TryEntryPathIn(string manifestJson, string targetDir, out string path)
    {
        path = Reeve.Application.Versioning.PluginEntryResolver.ResolveManifest(manifestJson, hostRuntime, targetDir).Entry
            is Reeve.Application.Versioning.PluginEntry.Resolved resolved
                ? resolved.EntryPath
                : string.Empty;
        return path.Length > 0;
    }

    internal string EntryPathIn(string manifestJson, string targetDir) =>
        TryEntryPathIn(manifestJson, targetDir, out var path)
            ? path
            : throw new PluginInstallFailedException(PluginRepositoryService.InvalidManifestCode, "The plugin manifest names no usable entry.");

    internal async Task<int> RevalidateInstalledSignaturesAsync(
        PluginRepository repo,
        CancellationToken cancellationToken,
        TrustedKeysConfig? trustedKeys = null)
    {
        var versionDirs = ListVersionDirs(repo);
        if (versionDirs.Length == 0) return 0;

        var candidates = PluginSigningKeyResolver.Resolve(
            repo.PublicKeyMlDsa65,
            repo.SignedByIdentifier,
            trustedKeys ?? await trustedKeysSource.ReadAsync(cancellationToken));

        var installedVersions = await RetiredSignatureRelevance.InstalledVersionsAsync(db, repo.Id, cancellationToken);
        var onDiskByType = await GroupOnDiskByTypeAsync(repo, versionDirs, installedVersions, cancellationToken);
        if (onDiskByType.Count == 0) return 0;

        var installations = await db.PluginInstallations
            .Where(i => i.RepositoryId == repo.Id)
            .ToListAsync(cancellationToken);

        var updated = 0;
        foreach (var (typeId, forType) in onDiskByType)
        {
            var installation = PluginInstallationPrecedence.Pick(installations, typeId);
            if (installation is not null && Revalidate(typeId, forType, installation, candidates))
                updated++;
        }

        if (updated > 0) await db.SaveChangesAsync(cancellationToken);
        return updated;
    }

    private string[] ListVersionDirs(PluginRepository repo)
    {
        var repoRoot = Path.Combine(PluginRepositoryService.ResolveInstallRoot(options), repo.Id.ToString("D"));
        try
        {
            return Directory.Exists(repoRoot) ? Directory.GetDirectories(repoRoot) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogRevalidationRootUnreadable(logger, ex, repo.Id);
            return [];
        }
    }

    private async Task<Dictionary<string, List<OnDiskVersion>>> GroupOnDiskByTypeAsync(
        PluginRepository repo, string[] versionDirs, IReadOnlySet<string> installedVersions, CancellationToken cancellationToken)
    {
        var manifestByVersion = (await db.PluginRepositoryReleases.AsNoTracking()
                .Where(r => r.RepositoryId == repo.Id)
                .Select(r => new { r.Version, r.ManifestJson })
                .ToListAsync(cancellationToken))
            .GroupBy(r => r.Version, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().ManifestJson, StringComparer.Ordinal);

        var onDiskByType = new Dictionary<string, List<OnDiskVersion>>(StringComparer.Ordinal);
        foreach (var dir in versionDirs)
        {
            if (ReadOnDiskVersion(repo, dir, manifestByVersion, installedVersions) is not { } onDisk) continue;
            if (!onDiskByType.TryGetValue(onDisk.Manifest.PluginTypeId, out var forType))
                onDiskByType[onDisk.Manifest.PluginTypeId] = forType = [];
            forType.Add(onDisk);
        }

        return onDiskByType;
    }

    private OnDiskVersion? ReadOnDiskVersion(PluginRepository repo, string dir, Dictionary<string, string> manifestByVersion, IReadOnlySet<string> installedVersions)
    {
        var version = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!manifestByVersion.TryGetValue(version, out var manifestJson)) return null;

        ManifestDocument manifest;
        try { manifest = PluginReleaseManifest.ParseManifest(manifestJson); }
        catch (PluginInstallFailedException ex)
        {
            if (ex.Reason == Reeve.Application.Versioning.PluginManifestEra.SignatureRetiredCode)
                logger.Log(
                    RetiredSignatureRelevance.Matters(version, installedVersions, null) ? LogLevel.Warning : LogLevel.Debug,
                    "Signing-key revalidation: version {Version} of repository {RepositoryId} is not revalidated ({Reason}); its signature verdict is left untouched. {Detail}",
                    version, repo.Id, ex.Reason, ex.Message);
            return null;
        }

        return string.IsNullOrWhiteSpace(manifest.PluginTypeId) ? null : new OnDiskVersion(version, dir, manifest, manifestJson);
    }

    private bool Revalidate(
        string typeId, List<OnDiskVersion> forType, PluginInstallation installation, IReadOnlyList<SigningKeyCandidate> candidates)
    {
        var pinned = PickPinnedVersion(forType, installation.InstalledVersion);
        if (pinned is null)
        {
            logger.LogWarning(
                "Signing-key revalidation: '{PluginTypeId}' is pinned at version {Installed}, which this replica "
                + "does not hold (on disk: [{OnDisk}]). Its signature verdict is left untouched, because the "
                + "loader refuses that record too.",
                typeId, installation.InstalledVersion, string.Join(", ", forType.Select(c => c.Version)));
            return false;
        }

        var manifest = pinned.Manifest;
        if (string.IsNullOrWhiteSpace(manifest.DllAssetName)) return false;

        var result = manifest.Builds is not null
            ? RevalidateBuilds(typeId, pinned, candidates)
            : VerifyResolvedEntry(pinned, candidates);
        if (result is null) return false;

        if (result.Status == installation.SignatureStatus
            && string.Equals(installation.VerifyingPublicKeyMlDsa65, result.VerifyingPublicKeyMlDsa65, StringComparison.Ordinal))
            return false;

        installation.SetSignature(result.Status, result.VerifyingPublicKeyMlDsa65);
        return true;
    }

    private SignatureVerificationResult? RevalidateBuilds(
        string typeId, OnDiskVersion pinned, IReadOnlyList<SigningKeyCandidate> candidates)
    {
        try
        {
            return PluginBuildVerifier.Revalidate(pinned.Json, pinned.Dir, pinned.Manifest.DllAssetName!, pinned.Manifest.SignedBy, candidates);
        }
        catch (PluginInstallFailedException ex)
        {
            logger.LogWarning(
                "Signing-key revalidation: the builds of '{PluginTypeId}' cannot be judged ({Detail}); its signature verdict is left untouched.",
                typeId, ex.Message);
            return null;
        }
    }

    private SignatureVerificationResult? VerifyResolvedEntry(OnDiskVersion pinned, IReadOnlyList<SigningKeyCandidate> candidates)
    {
        var resolved = Reeve.Application.Versioning.PluginEntryResolver.Resolve(pinned.Json, pinned.Dir, hostRuntime);
        if (resolved.Entry is not Reeve.Application.Versioning.PluginEntry.Resolved selected) return null;
        var dllPath = selected.EntryPath;
        if (!File.Exists(dllPath)) return null;

        return PluginSignatureVerifier.VerifyBuild(
            dllPath, pinned.Json, selected.Build?.TargetFramework, resolved.Release.Signature, pinned.Manifest.SignedBy, candidates);
    }

    private static OnDiskVersion? PickPinnedVersion(List<OnDiskVersion> forType, string? installedVersion)
    {
        if (string.IsNullOrWhiteSpace(installedVersion))
            return HighestVersion(forType);

        return forType.Find(candidate => string.Equals(candidate.Version, installedVersion, StringComparison.Ordinal))
            ?? forType.Find(candidate => string.Equals(candidate.Manifest.Version, installedVersion, StringComparison.OrdinalIgnoreCase));
    }

    private static OnDiskVersion HighestVersion(List<OnDiskVersion> forType)
    {
        var highest = forType[0];
        foreach (var candidate in forType)
            if (PluginRepositorySynchronizer.IsHigherVersion(candidate.Version, highest.Version)) highest = candidate;
        return highest;
    }

    private sealed record OnDiskVersion(string Version, string Dir, ManifestDocument Manifest, string Json);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Signing-key revalidation: plugins root for repository {RepoId} is unreadable; skipping.")]
    private static partial void LogRevalidationRootUnreadable(ILogger logger, Exception exception, Guid repoId);
}
