using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginReleaseInstaller(
    ReeveDbContext db,
    IAuthorizationService authorizationService,
    IAuditWriter auditWriter,
    ILogger<PluginRepositoryService> logger,
    PluginTypeActivationGate typeActivationGate,
    IDeploymentCapabilities capabilities,
    IPluginVersionPruner? versionPruner,
    IPluginArtifactRetention? artifactRetention,
    PluginsOptions options,
    IPluginInstallGate installGate,
    PluginArtifactDownloader downloader,
    PluginInstallLocks locks,
    PluginInstallAdmission admission,
    PluginArtifactStaging staging,
    PluginInstanceConfigMerge configMerge,
    PluginInstallGrantCommit grantCommit,
    PluginInstallWorkloadUpdate workloadUpdate,
    PluginInstallActivation activation,
    PluginInstallCounts installCounts)
{
    public Task<InstallPluginFromRepositoryResponse> InstallAsync(
        Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor,
        CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.PluginInstall, caller, "Installing or updating a plugin type is refused.");
        return InstallWithLockAsync(actorUserId, repositoryId, request, isAutoUpdate: false, cancellationToken, caller);
    }

    internal async Task<InstallPluginFromRepositoryResponse> InstallWithLockAsync(
        Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, bool isAutoUpdate, CancellationToken cancellationToken,
        CapabilityCaller caller = CapabilityCaller.Actor)
    {
        using var autoUpdateAudit = isAutoUpdate ? Reeve.Infrastructure.Auditing.AutoUpdateAuditScope.Enter() : null;
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Version))
            throw new ArgumentException("version is required.", nameof(request));

        InstallPluginFromRepositoryResponse response;
        IReadOnlyList<PluginInstallation>? recordsBefore = null;
        await using (var installLock = await locks.AcquireInstallLockAsync(repositoryId, request.Version, isAutoUpdate, cancellationToken))
        {
            if (versionPruner is not null || artifactRetention is not null)
            {
                recordsBefore = await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken);
            }

            response = await InstallInternalAsync(
                actorUserId, repositoryId, request, isAutoUpdate, installLock.Lost, cancellationToken, caller);
        }

        RetentionTask = StartRetention(versionPruner, artifactRetention, logger, repositoryId, response, recordsBefore);

        return response;
    }

    internal Task RetentionTask { get; private set; } = Task.CompletedTask;

    internal static string? ReplacedByInPlaceUpdate(
        InstallPluginFromRepositoryResponse response, IReadOnlyList<PluginInstallation>? recordsBefore)
    {
        if (recordsBefore is null
            || response.WorkloadUpdateIntentId is not null
            || response.HostUpgradeReason is not null
            || response.ArtifactRejectedReason is not null)
        {
            return null;
        }

        var replaced = PluginInstallationPrecedence.Pick(recordsBefore, response.PluginTypeId)?.InstalledVersion;
        return string.IsNullOrWhiteSpace(replaced) ? null : replaced;
    }

    internal static Task StartRetention(
        IPluginVersionPruner? pruner,
        IPluginArtifactRetention? retention,
        ILogger logger,
        Guid repositoryId,
        InstallPluginFromRepositoryResponse response,
        IReadOnlyList<PluginInstallation>? recordsBefore)
    {
        if (ReplacedByInPlaceUpdate(response, recordsBefore) is not { } replaced)
        {
            return Task.CompletedTask;
        }

        return Task.Run(async () =>
        {
            try
            {
                if (pruner is not null)
                {
                    await pruner.PruneAsync(repositoryId, response.PluginTypeId, response.Version, replaced, CancellationToken.None);
                }

                if (retention is not null)
                {
                    await retention.ReclaimAsync(repositoryId, response.PluginTypeId, response.Version, replaced, CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Plugin retention after the update of '{PluginTypeId}' to {Version} failed.", response.PluginTypeId, response.Version);
            }
        });
    }

    private async Task<InstallPluginFromRepositoryResponse> InstallInternalAsync(
        Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, bool isAutoUpdate,
        CancellationToken installLockLost, CancellationToken cancellationToken, CapabilityCaller caller = CapabilityCaller.Actor)
    {
        var attempt = await admission.AdmitAsync(actorUserId, repositoryId, request, isAutoUpdate, caller, installLockLost, cancellationToken);
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);

        PluginOperationAbandonedException.ThrowIfLost("its download", installLockLost);

        using var exclusiveActivation = attempt.InterceptForWorkloadUpdate
            ? null
            : await typeActivationGate.EnterAsync(manifest.PluginTypeId, cancellationToken).ConfigureAwait(false);
        using var inFlightInstall = await installGate.EnterAsync(manifest.PluginTypeId, cancellationToken).ConfigureAwait(false);
        using var layerStaging = await CreateLayerStagingAsync(attempt, cancellationToken);

        var staged = await staging.StageAsync(attempt, layerStaging, cancellationToken);
        await configMerge.SaveAsync(attempt, cancellationToken);

        PluginOperationAbandonedException.ThrowIfLost("committing its record", installLockLost);

        await PutInstalledArtifactAsync(attempt, staged, cancellationToken);
        layerStaging.Promote(attempt.TargetDir);
        PluginInstalledArtifacts.TrySetRestrictivePosixPermissions(attempt.TargetDir, logger);

        var committed = await grantCommit.CommitAsync(attempt, staged.Signature, cancellationToken);

        cancellationToken = CancellationToken.None;

        await grantCommit.AnnounceAsync(attempt, cancellationToken);

        if (attempt.InterceptForWorkloadUpdate)
            return await workloadUpdate.StageAsync(attempt, committed, cancellationToken);

        var hotLoad = await activation.ActivateAsync(attempt, cancellationToken);

        await installCounts.TryIncrementInstallCountAsync(repo.Id, release.Version, cancellationToken);

        await auditWriter.WriteAsync(
            attempt.ReleaseEntry("plugin.install.succeeded", new
            {
                repo.Slug,
                release.Version,
                manifest.PluginTypeId,
                assemblyPath = attempt.TargetPath,
            }),
            cancellationToken);

        var (requiresRestart, hostUpgradeReason, artifactRejectedReason) = PluginHotActivation.ResponseFields(hotLoad);
        return attempt.Response(
            requiresRestart: requiresRestart,
            hostUpgradeReason: hostUpgradeReason,
            artifactRejectedReason: artifactRejectedReason);
    }

    private async Task<PluginLayerStaging> CreateLayerStagingAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        try
        {
            return PluginLayerStaging.Create(PluginLayerStaging.ResolveRoot(options));
        }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(attempt.Failed(attempt.Refusal(ex.Reason)), cancellationToken);
            throw;
        }
    }

    private async Task PutInstalledArtifactAsync(PluginInstallAttempt attempt, StagedPluginArtifact staged, CancellationToken cancellationToken)
    {
        try
        {
            await downloader.PutInstalledArtifactAsync(attempt.Release, staged.StagedPath, staged.OciLayerBlob, cancellationToken);
        }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { attempt.Repo.Slug, attempt.Release.Version, reason = ex.Reason }),
                cancellationToken);
            throw;
        }
    }
}
