using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Alerts.Following;
using Microsoft.EntityFrameworkCore;
using IAuditWriter = Reeve.Application.Auditing.IAuditWriter;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public static class PluginInstallationWriter
{
    public static async Task<PluginInstallation?> UpsertAsync(
        ReeveDbContext db, IBusinessEvents events, Guid repositoryId, string pluginTypeId, string version,
        Guid installedByUserId, DateTimeOffset nowUtc, CancellationToken cancellationToken,
        SignatureStatus signatureStatus = SignatureStatus.Unknown, string? verifyingPublicKey = null,
        string? artifactSha256 = null, string? artifactManifestJson = null,
        IAuditWriter? audit = null)
    {
        if (repositoryId == PluginGrant.BundledRepositoryId)
        {
            return null;
        }

        var row = await db.PluginInstallations
            .SingleOrDefaultAsync(i => i.PluginTypeId == pluginTypeId, cancellationToken);
        if (row is null)
        {
            row = new PluginInstallation(repositoryId, pluginTypeId, version, installedByUserId, nowUtc);
            row.SetSignature(signatureStatus, verifyingPublicKey);
            row.SetArtifactSnapshot(artifactSha256, artifactManifestJson);
            db.PluginInstallations.Add(row);
            events.Raise(db, new PluginTypeChanged(pluginTypeId));
        }
        else if (row.RepositoryId != repositoryId)
        {
            row.SwitchSource(repositoryId, version, installedByUserId, nowUtc);
            row.SetSignature(signatureStatus, verifyingPublicKey);
            row.SetArtifactSnapshot(artifactSha256, artifactManifestJson);
        }
        else
        {
            var versionMoved = !string.Equals(
                row.InstalledVersion, version.Trim(), StringComparison.Ordinal);
            if (versionMoved)
            {
                row.SetInstalledVersion(version, nowUtc);
            }

            if (signatureStatus != SignatureStatus.Unknown || versionMoved)
            {
                row.SetSignature(signatureStatus, verifyingPublicKey);
            }

            if (versionMoved || !string.IsNullOrWhiteSpace(artifactSha256))
            {
                row.SetArtifactSnapshot(artifactSha256, artifactManifestJson);
            }
        }

        await FollowInstallAsync(db, row, audit, cancellationToken);
        return row;
    }

    public static async Task RetireOtherGrantsAsync(
        ReeveDbContext db, Guid repositoryId, string pluginTypeId, CancellationToken cancellationToken)
    {
        var staleGrants = await db.PluginGrants
            .Where(g => g.RepositoryId != repositoryId && g.RepositoryId != PluginGrant.BundledRepositoryId
                && g.PluginTypeId == pluginTypeId)
            .ToListAsync(cancellationToken);
        db.PluginGrants.RemoveRange(staleGrants);
    }

    private static async Task FollowInstallAsync(
        ReeveDbContext db, PluginInstallation installation, IAuditWriter? audit, CancellationToken cancellationToken)
    {
        var subscription = await db.PluginAutoUpdateSubscriptions
            .FirstOrDefaultAsync(s => s.PluginTypeId == installation.PluginTypeId, cancellationToken);
        if (subscription is null)
        {
            return;
        }

        subscription.FollowInstall(
            AutoUpdateMatcher.BaselineAfterInstall(subscription.Mode, subscription.BaselineVersion, installation.InstalledVersion),
            installation.InstalledVersion);

        var sourceSwitched = subscription.RepositoryId != installation.RepositoryId;
        if (sourceSwitched)
        {
            subscription.RetargetSource(installation.RepositoryId);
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
}
