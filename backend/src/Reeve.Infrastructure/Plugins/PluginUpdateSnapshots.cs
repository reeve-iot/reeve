using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginUpdateSnapshots(
    ReeveDbContext db,
    ITrustedKeysSource trustedKeysSource,
    ILogger<PluginRepositoryService> logger,
    PluginsOptions options)
{
    internal async Task<Reeve.PluginAbstractions.PluginManifestPermissions?> RequestedPermissionsForVersionAsync(
        Guid repositoryId,
        string version,
        CancellationToken cancellationToken)
    {
        var release = await db.PluginRepositoryReleases.AsNoTracking()
            .FirstOrDefaultAsync(r => r.RepositoryId == repositoryId && r.Version == version, cancellationToken);
        if (release is null)
        {
            return null;
        }

        try
        {
            return PluginReleaseManifest.ParseManifest(release.ManifestJson, logger).Permissions;
        }
        catch (PluginInstallFailedException)
        {
            return null;
        }
    }

    internal async Task<PluginSnapshot?> BuildCandidateSnapshotForVersionAsync(
        Guid repositoryId, string version, CancellationToken cancellationToken, string? previousVerifyingKey = null)
    {
        var release = await db.PluginRepositoryReleases
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.RepositoryId == repositoryId && r.Version == version, cancellationToken);
        if (release is null) return null;

        var repo = await db.PluginRepositories
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);
        if (repo is null) return null;

        ManifestDocument manifest;
        try { manifest = PluginReleaseManifest.ParseManifest(release.ManifestJson, logger); }
        catch (PluginInstallFailedException) { return null; }

        var candidates = PluginSigningKeyResolver.ThatAccept(
            PluginSigningKeyResolver.ResolveForRepository(repo, await trustedKeysSource.ReadAsync(cancellationToken)),
            manifest.SignedBy);
        var predictedStatus = PluginArtifactVerification.PredictSignatureStatus(
            Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(release.ManifestJson).Signature, candidates.Count > 0);
        var predictedKey = predictedStatus != SignatureStatus.Verified
            ? null
            : candidates.Any(c => c.PublicKeyMlDsa65 == previousVerifyingKey)
                ? previousVerifyingKey
                : candidates[0].PublicKeyMlDsa65;

        var assetName = manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Native
            ? (manifest.DllAssetName ?? string.Empty)
            : (manifest.ModuleAssetName ?? string.Empty);

        return new PluginSnapshot(
            manifest.PluginTypeId,
            assetName,
            manifest.SignedBy,
            predictedStatus,
            predictedKey,
            manifest.Capabilities,
            manifest.Version,
            PluginReleaseManifest.AnomalyDigest(manifest, release.Sha256),
            manifest.Loader);
    }

    internal async Task<PluginSnapshot?> BuildPreviousSnapshotAsync(
        Guid repositoryId, string pluginTypeId, string candidateVersion, CancellationToken cancellationToken)
    {
        var installations = await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken);
        var sourceRepositoryId = PluginInstallationPrecedence.Pick(installations, pluginTypeId)?.RepositoryId ?? repositoryId;
        var repoRoot = Path.Combine(PluginInstalledArtifacts.ResolveInstallRoot(options), sourceRepositoryId.ToString("D"));
        var onDisk = Directory.Exists(repoRoot)
            ? await PreviousSnapshotAsync(repoRoot, pluginTypeId, candidateVersion, installations, logger, cancellationToken)
            : null;
        return onDisk ?? await SnapshotOfRetiredInstallAsync(installations, pluginTypeId, cancellationToken);
    }

    private async Task<PluginSnapshot?> SnapshotOfRetiredInstallAsync(
        IReadOnlyList<PluginInstallation> installations, string pluginTypeId, CancellationToken cancellationToken)
    {
        var record = PluginInstallationPrecedence.Pick(installations, pluginTypeId);
        if (record is null)
            return null;
        var manifestJson = string.IsNullOrWhiteSpace(record.ArtifactManifestJson)
            ? await db.PluginRepositoryReleases.AsNoTracking()
                .Where(r => r.RepositoryId == record.RepositoryId && r.Version == record.InstalledVersion)
                .Select(r => r.ManifestJson)
                .FirstOrDefaultAsync(cancellationToken)
            : record.ArtifactManifestJson;
        return SnapshotOfRetiredRecord(manifestJson, installations, pluginTypeId, logger);
    }

    internal async Task<IReadOnlyList<PluginUpdateAnomaly>> SourceChangeAnomaliesAsync(
        Guid repositoryId, string pluginTypeId, CancellationToken cancellationToken)
    {
        var record = PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken), pluginTypeId);
        if (record is null || record.RepositoryId == repositoryId)
            return [];

        var slugs = await db.PluginRepositories.AsNoTracking()
            .Where(r => r.Id == record.RepositoryId || r.Id == repositoryId)
            .ToDictionaryAsync(r => r.Id, r => r.Slug, cancellationToken);
        return
        [
            new PluginUpdateAnomaly(PluginAnomalyCodes.SourceRepositoryChanged, PluginAnomalySeverity.Critical,
                slugs.GetValueOrDefault(record.RepositoryId) ?? record.RepositoryId.ToString("D"),
                slugs.GetValueOrDefault(repositoryId) ?? repositoryId.ToString("D")),
        ];
    }

    internal static async Task<PluginSnapshot?> PreviousSnapshotAsync(
        string repoRoot, string pluginTypeId, string candidateVersion, IReadOnlyList<PluginInstallation> installations,
        ILogger logger, CancellationToken cancellationToken)
    {
        static bool IsHigher(string candidateA, string currentBest) =>
            AutoUpdateMatcher.TryParse(candidateA, out var a) && AutoUpdateMatcher.TryParse(currentBest, out var b)
                ? AutoUpdateMatcher.Compare(a, b) > 0
                : string.CompareOrdinal(candidateA, currentBest) > 0;

        PluginSnapshot? best = null;
        string? bestVersion = null;
        foreach (var dir in Directory.GetDirectories(repoRoot))
        {
            var version = Path.GetFileName(dir);
            var manifestPath = Path.Combine(dir, InstalledPluginManifest.FileName);
            if (!File.Exists(manifestPath))
                continue;
            ManifestDocument prevManifest;
            bool retiredSignature;
            try
            {
                var prevManifestJson = await File.ReadAllTextAsync(manifestPath, cancellationToken);
                retiredSignature = PluginSignatureVerifier.TryStripRetiredAlgorithmSignatures(prevManifestJson, out var readable);
                prevManifest = PluginReleaseManifest.ParseManifest(readable, logger);
            }
            catch (PluginInstallFailedException) { continue; }

            if (!string.Equals(prevManifest.PluginTypeId.Trim(), pluginTypeId.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            var priorRecord = PluginInstallationPrecedence.Pick(installations, pluginTypeId);
            if (priorRecord is null)
                continue;
            var isCandidate = string.Equals(version, candidateVersion, StringComparison.Ordinal);
            if (isCandidate && !string.Equals(priorRecord.InstalledVersion, candidateVersion, StringComparison.Ordinal))
                continue;

            if (bestVersion is null || IsHigher(version, bestVersion))
            {
                bestVersion = version;
                best = SnapshotOfInstalled(prevManifest, priorRecord, version, retiredSignature);
            }
        }
        return best;
    }

    private static PluginSnapshot SnapshotOfInstalled(
        ManifestDocument manifest, PluginInstallation record, string version, bool signedUnderRetiredAlgorithm)
    {
        var asset = manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Native
            ? (manifest.DllAssetName ?? string.Empty)
            : (manifest.ModuleAssetName ?? string.Empty);
        var digest = manifest.Builds is null
            ? manifest.Sha256
            : PluginReleaseManifest.AnomalyDigest(manifest, string.Equals(record.InstalledVersion, version, StringComparison.Ordinal)
                ? record.ArtifactSha256 ?? string.Empty : string.Empty);
        return new PluginSnapshot(
            manifest.PluginTypeId,
            asset,
            manifest.SignedBy,
            record.SignatureStatus,
            record.VerifyingPublicKeyMlDsa65,
            manifest.Capabilities,
            manifest.Version,
            digest,
            manifest.Loader)
        {
            SignedUnderRetiredAlgorithm = signedUnderRetiredAlgorithm,
        };
    }

    internal static PluginSnapshot? SnapshotOfRetiredRecord(
        string? manifestJson, IReadOnlyList<PluginInstallation> installations, string pluginTypeId, ILogger logger)
    {
        var record = PluginInstallationPrecedence.Pick(installations, pluginTypeId);
        if (record is null || !PluginSignatureVerifier.TryStripRetiredAlgorithmSignatures(manifestJson, out var readable))
            return null;
        try
        {
            return SnapshotOfInstalled(PluginReleaseManifest.ParseManifest(readable, logger), record, record.InstalledVersion, true);
        }
        catch (PluginInstallFailedException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Installed release '{Version}' of repository {RepositoryId} has an unreadable manifest; the install-time feasibility gate has no previous side and stands down.")]
    internal static partial void LogInstalledReleaseManifestUnreadable(ILogger logger, Exception exception, string version, Guid repositoryId);
}
