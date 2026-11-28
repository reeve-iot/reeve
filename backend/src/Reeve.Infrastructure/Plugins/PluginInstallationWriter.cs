using Microsoft.EntityFrameworkCore;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public static class PluginInstallationWriter
{
    public static async Task<PluginInstallation?> UpsertAsync(
        ReeveDbContext db, Guid repositoryId, string pluginTypeId, string version,
        Guid installedByUserId, DateTimeOffset nowUtc, CancellationToken cancellationToken,
        SignatureStatus signatureStatus = SignatureStatus.Unknown, string? verifyingPublicKey = null,
        string? artifactSha256 = null, string? artifactManifestJson = null,
        IAuditWriter? audit = null)
    {
        if (repositoryId == PluginGrant.BundledRepositoryId)
        {
            return null;
        }

        var foldedTypeId = pluginTypeId.Trim().ToLowerInvariant();
        var tombstones = await db.PluginUninstallTombstones
            .Where(tombstone => tombstone.TypeId == foldedTypeId)
            .ToListAsync(cancellationToken);
        db.PluginUninstallTombstones.RemoveRange(tombstones);

        var forRepository = await db.PluginInstallations
            .Where(i => i.RepositoryId == repositoryId)
            .ToListAsync(cancellationToken);

        var existing = PluginInstallationPrecedence.Pick(forRepository, pluginTypeId);
        if (existing is not null)
        {
            var versionMoved = !string.Equals(
                existing.InstalledVersion, version?.Trim(), StringComparison.Ordinal);
            if (versionMoved)
            {
                existing.SetInstalledVersion(version, nowUtc);
            }

            if (signatureStatus != SignatureStatus.Unknown)
            {
                existing.SetSignature(signatureStatus, verifyingPublicKey);
            }
            else if (versionMoved && !existing.TryAdoptStagedSignature())
            {
                existing.SetSignature(SignatureStatus.Unknown, null);
            }

            if (versionMoved || !string.IsNullOrWhiteSpace(artifactSha256))
            {
                existing.SetArtifactSnapshot(artifactSha256, artifactManifestJson);
            }

            await FollowInstallAsync(db, pluginTypeId, audit, cancellationToken);
            return existing;
        }

        var created = new PluginInstallation(repositoryId, pluginTypeId, version, installedByUserId, nowUtc);
        created.SetSignature(signatureStatus, verifyingPublicKey);
        created.SetArtifactSnapshot(artifactSha256, artifactManifestJson);
        db.PluginInstallations.Add(created);
        await FollowInstallAsync(db, pluginTypeId, audit, cancellationToken);
        return created;
    }

    public static async Task RetireOtherSourcesAsync(
        ReeveDbContext db, Guid repositoryId, string pluginTypeId, CancellationToken cancellationToken)
    {
        var key = pluginTypeId.Trim().ToLowerInvariant();
        var others = await db.PluginInstallations
            .Where(i => i.RepositoryId != repositoryId && i.PluginTypeId.Trim().ToLower() == key)
            .ToListAsync(cancellationToken);
        db.PluginInstallations.RemoveRange(others);

        var staleGrants = await db.PluginGrants
            .Where(g => g.RepositoryId != repositoryId && g.RepositoryId != PluginGrant.BundledRepositoryId
                && g.PluginTypeId.Trim().ToLower() == key)
            .ToListAsync(cancellationToken);
        db.PluginGrants.RemoveRange(staleGrants);
    }

    public static async Task<bool> HoldsOtherSourceAsync(
        ReeveDbContext db, Guid repositoryId, string pluginTypeId, CancellationToken cancellationToken)
    {
        var key = pluginTypeId.Trim().ToLowerInvariant();
        return await db.PluginInstallations
            .AnyAsync(i => i.RepositoryId != repositoryId && i.PluginTypeId.Trim().ToLower() == key, cancellationToken);
    }

    private static async Task FollowInstallAsync(
        ReeveDbContext db, string pluginTypeId, IAuditWriter? audit, CancellationToken cancellationToken)
    {
        var key = pluginTypeId.Trim().ToLowerInvariant();
        var subscription = await db.PluginAutoUpdateSubscriptions
            .FirstOrDefaultAsync(s => s.PluginTypeId.Trim().ToLower() == key, cancellationToken);
        if (subscription is null)
        {
            return;
        }

        var stored = await db.PluginInstallations.ToListAsync(cancellationToken);
        var speaking = PluginInstallationPrecedence.Pick(
            stored.Concat(db.PluginInstallations.Local).DistinctBy(i => i.Id), pluginTypeId);
        if (speaking is null)
        {
            return;
        }

        subscription.FollowInstall(
            AutoUpdateMatcher.BaselineAfterInstall(subscription.Mode, subscription.BaselineVersion, speaking.InstalledVersion),
            speaking.InstalledVersion);

        var sourceSwitched = subscription.RepositoryId != speaking.RepositoryId;
        if (sourceSwitched)
        {
            subscription.RetargetSource(speaking.RepositoryId);
        }

        if (subscription.PendingApprovalVersion is { } parked
            && (sourceSwitched || !AutoUpdateMatcher.Permits(subscription.Mode, subscription.BaselineVersion, parked)))
        {
            subscription.ClearPendingApproval();
            if (audit is not null)
            {
                await audit.WriteAsync(new Reeve.Application.Auditing.AuditEntry(null, "plugin.autoupdate.park_superseded",
                    "PluginAutoUpdateSubscription", subscription.Id,
                    new { subscription.PluginTypeId, parkedVersion = parked, baselineVersion = subscription.BaselineVersion }),
                    cancellationToken);
            }
        }
    }

    public static async Task<bool> StageVerdictAsync(
        ReeveDbContext db, Guid repositoryId, string pluginTypeId, string version,
        SignatureStatus signatureStatus, string? verifyingPublicKey, CancellationToken cancellationToken)
    {
        if (repositoryId == PluginGrant.BundledRepositoryId)
        {
            return false;
        }

        var stored = await db.PluginInstallations
            .Where(i => i.RepositoryId == repositoryId)
            .ToListAsync(cancellationToken);
        var forRepository = stored
            .Concat(db.PluginInstallations.Local.Where(i => i.RepositoryId == repositoryId))
            .DistinctBy(i => i.Id);

        var existing = PluginInstallationPrecedence.Pick(forRepository, pluginTypeId);
        if (existing is null)
        {
            return false;
        }

        existing.StageSignature(version, signatureStatus, verifyingPublicKey);
        return true;
    }
}
