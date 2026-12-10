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
    internal bool TryEntryPathIn(string manifestJson, string targetDir, string nonNativeAssetName, out string path)
    {
        var entry = Reeve.Application.Versioning.PluginEntryResolver.ResolveManifest(manifestJson, hostRuntime, targetDir).Entry;
        path = entry switch
        {
            Reeve.Application.Versioning.PluginEntry.Resolved native => native.EntryPath,
            Reeve.Application.Versioning.PluginEntry.NotNative => Path.Combine(targetDir, nonNativeAssetName),
            _ => string.Empty,
        };
        return path.Length > 0;
    }

    internal string EntryPathIn(string manifestJson, string targetDir, string nonNativeAssetName) =>
        TryEntryPathIn(manifestJson, targetDir, nonNativeAssetName, out var path)
            ? path
            : throw new PluginInstallFailedException(PluginRepositoryService.InvalidManifestCode, "The plugin manifest names no usable entry.");

    internal async Task<int> RevalidateInstalledSignaturesAsync(
        PluginRepository repo,
        CancellationToken cancellationToken,
        TrustedKeysConfig? trustedKeys = null)
    {
        var repoRoot = Path.Combine(PluginRepositoryService.ResolveInstallRoot(options), repo.Id.ToString("D"));
        string[] versionDirs;
        try
        {
            if (!Directory.Exists(repoRoot)) return 0;
            versionDirs = Directory.GetDirectories(repoRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogRevalidationRootUnreadable(logger, ex, repo.Id);
            return 0;
        }
        if (versionDirs.Length == 0) return 0;

        var candidates = PluginSigningKeyResolver.Resolve(
            repo.PublicKeyMlDsa65,
            repo.SignedByIdentifier,
            trustedKeys ?? await trustedKeysSource.ReadAsync(cancellationToken));

        var manifestByVersion = (await db.PluginRepositoryReleases.AsNoTracking()
                .Where(r => r.RepositoryId == repo.Id)
                .Select(r => new { r.Version, r.ManifestJson })
                .ToListAsync(cancellationToken))
            .GroupBy(r => r.Version, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().ManifestJson, StringComparer.Ordinal);

        var onDiskByType = new Dictionary<string, List<(string Version, string Dir, ManifestDocument Manifest, string Json)>>(StringComparer.Ordinal);
        foreach (var dir in versionDirs)
        {
            var version = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!manifestByVersion.TryGetValue(version, out var manifestJson)) continue;

            ManifestDocument manifest;
            try { manifest = PluginReleaseManifest.ParseManifest(manifestJson); }
            catch (PluginInstallFailedException ex)
            {
                if (ex.Reason == Reeve.Application.Versioning.PluginManifestEra.SignatureRetiredCode)
                    logger.LogWarning(
                        "Signing-key revalidation: version {Version} of repository {RepositoryId} is not revalidated ({Reason}); its signature verdict is left untouched. {Detail}",
                        version, repo.Id, ex.Reason, ex.Message);
                continue;
            }

            if (string.IsNullOrWhiteSpace(manifest.PluginTypeId)) continue;
            if (!onDiskByType.TryGetValue(manifest.PluginTypeId, out var forType))
                onDiskByType[manifest.PluginTypeId] = forType = [];
            forType.Add((version, dir, manifest, manifestJson));
        }
        if (onDiskByType.Count == 0) return 0;

        var installations = await db.PluginInstallations
            .Where(i => i.RepositoryId == repo.Id)
            .ToListAsync(cancellationToken);

        var updated = 0;
        foreach (var (typeId, forType) in onDiskByType)
        {
            var installation = PluginInstallationPrecedence.Pick(installations, typeId);
            if (installation is null) continue;

            var pinned = PickPinnedVersion(forType, installation.InstalledVersion);
            if (pinned is null)
            {
                logger.LogWarning(
                    "Signing-key revalidation: '{PluginTypeId}' is pinned at version {Installed}, which this replica "
                    + "does not hold (on disk: [{OnDisk}]). Its signature verdict is left untouched, because the "
                    + "loader refuses that record too.",
                    typeId, installation.InstalledVersion, string.Join(", ", forType.Select(c => c.Version)));
                continue;
            }
            var (_, dir, manifest, manifestJson) = pinned.Value;

            if (manifest.Loader != Reeve.PluginAbstractions.PluginLoaderKind.Native) continue;
            if (string.IsNullOrWhiteSpace(manifest.DllAssetName)) continue;
            SignatureVerificationResult result;
            if (manifest.Builds is not null)
            {
                try
                {
                    result = PluginBuildVerifier.Revalidate(manifestJson, dir, manifest.DllAssetName, manifest.SignedBy, candidates);
                }
                catch (PluginInstallFailedException ex)
                {
                    logger.LogWarning(
                        "Signing-key revalidation: the builds of '{PluginTypeId}' cannot be judged ({Detail}); its signature verdict is left untouched.",
                        typeId, ex.Message);
                    continue;
                }
            }
            else
            {
                var resolved = Reeve.Application.Versioning.PluginEntryResolver.Resolve(manifestJson, dir, hostRuntime);
                if (resolved.Entry is not Reeve.Application.Versioning.PluginEntry.Resolved selected) continue;
                var dllPath = selected.EntryPath;
                if (!File.Exists(dllPath)) continue;

                result = PluginSignatureVerifier.VerifyBuild(
                    dllPath, manifestJson, selected.Build?.TargetFramework, resolved.Release.Signature, manifest.SignedBy, candidates);
            }

            if (result.Status == installation.SignatureStatus
                && string.Equals(installation.VerifyingPublicKeyMlDsa65, result.VerifyingPublicKeyMlDsa65, StringComparison.Ordinal))
                continue;

            installation.SetSignature(result.Status, result.VerifyingPublicKeyMlDsa65);
            updated++;
        }

        if (updated > 0) await db.SaveChangesAsync(cancellationToken);
        return updated;

        static (string Version, string Dir, ManifestDocument Manifest, string Json)? PickPinnedVersion(
            List<(string Version, string Dir, ManifestDocument Manifest, string Json)> forType,
            string? installedVersion)
        {
            if (string.IsNullOrWhiteSpace(installedVersion))
            {
                var highest = forType[0];
                foreach (var candidate in forType)
                    if (PluginRepositorySynchronizer.IsHigherVersion(candidate.Version, highest.Version)) highest = candidate;
                return highest;
            }

            foreach (var candidate in forType)
                if (string.Equals(candidate.Version, installedVersion, StringComparison.Ordinal)) return candidate;
            foreach (var candidate in forType)
                if (string.Equals(candidate.Manifest.Version, installedVersion, StringComparison.OrdinalIgnoreCase)) return candidate;
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Signing-key revalidation: plugins root for repository {RepoId} is unreadable; skipping.")]
    private static partial void LogRevalidationRootUnreadable(ILogger logger, Exception exception, Guid repoId);
}
