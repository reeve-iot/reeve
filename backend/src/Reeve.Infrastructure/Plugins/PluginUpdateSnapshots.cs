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
    ILogger<PluginRepositoryService> logger)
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

        return new PluginSnapshot(
            manifest.PluginTypeId,
            manifest.EntryAssetName ?? string.Empty,
            manifest.SignedBy,
            predictedStatus,
            predictedKey,
            manifest.Capabilities,
            manifest.Version,
            PluginReleaseManifest.AnomalyDigest(manifest, release.Sha256))
        {
            IsExecutable = manifest.IsExecutable,
        };
    }

    internal async Task<PluginSnapshot?> BuildPreviousSnapshotAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var record = PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken), pluginTypeId);
        if (record is null)
            return null;
        var manifestJson = string.IsNullOrWhiteSpace(record.ArtifactManifestJson)
            ? await db.PluginRepositoryReleases.AsNoTracking()
                .Where(r => r.RepositoryId == record.RepositoryId && r.Version == record.InstalledVersion)
                .Select(r => r.ManifestJson)
                .FirstOrDefaultAsync(cancellationToken)
            : record.ArtifactManifestJson;
        return SnapshotOf(record, manifestJson);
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

    private PluginSnapshot? SnapshotOf(PluginInstallation record, string? manifestJson)
    {
        if (string.IsNullOrWhiteSpace(manifestJson))
            return null;

        var signedUnderRetiredAlgorithm = PluginSignatureVerifier.TryStripRetiredAlgorithmSignatures(manifestJson, out var readable);
        ManifestDocument manifest;
        try { manifest = PluginReleaseManifest.ParseManifest(readable, logger); }
        catch (PluginInstallFailedException) { return null; }

        return new PluginSnapshot(
            manifest.PluginTypeId,
            manifest.EntryAssetName ?? string.Empty,
            manifest.SignedBy,
            record.SignatureStatus,
            record.VerifyingPublicKeyMlDsa65,
            manifest.Capabilities,
            manifest.Version,
            manifest.Builds is null
                ? manifest.Sha256
                : PluginReleaseManifest.AnomalyDigest(manifest, record.ArtifactSha256 ?? string.Empty))
        {
            IsExecutable = manifest.IsExecutable,
            SignedUnderRetiredAlgorithm = signedUnderRetiredAlgorithm,
        };
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Installed release '{Version}' of repository {RepositoryId} has an unreadable manifest; the install-time feasibility gate has no previous side and stands down.")]
    internal static partial void LogInstalledReleaseManifestUnreadable(ILogger logger, Exception exception, string version, Guid repositoryId);
}
