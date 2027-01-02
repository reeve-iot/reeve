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
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Workloads.Consent;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginReleaseInstaller(
    ReeveDbContext db,
    IAuthorizationService authorizationService,
    IAuditWriter auditWriter,
    ILogger<PluginRepositoryService> logger,
    IDeploymentCapabilities capabilities,
    IPluginArtifactRetention? artifactRetention,
    IPluginOperations operations,
    PluginPoolCheck poolCheck,
    TimeProvider time,
    PluginArtifactDownloader downloader,
    PluginInstallAdmission admission,
    PluginArtifactStaging staging,
    PluginInstanceConfigMerge configMerge,
    PluginInstallGrantCommit grantCommit,
    PluginInstallWorkloadUpdate workloadUpdate,
    PluginInstallActivation activation,
    PluginInstallCounts installCounts,
    IActivePluginUpdates activeUpdates,
    PluginConsentRefresh consentRefresh)
{
    internal static readonly TimeSpan Deadline = TimeSpan.FromMinutes(10);

    private const string RequiresConfirmationReason = "requires_confirmation";

    private const string InstallFailedReason = "install_failed";

    public Task<InstallPluginFromRepositoryResponse> InstallAsync(
        Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor,
        CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.PluginInstall, caller, "Installing or updating a plugin type is refused.");
        return InstallReleaseAsync(actorUserId, repositoryId, request, isAutoUpdate: false, cancellationToken, caller);
    }

    public Task<InstallPluginFromRepositoryResponse> InstallApprovedUpdateAsync(
        Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, PluginGrantReading reviewed,
        CapabilityCaller caller, CancellationToken cancellationToken)
    {
        capabilities.Ensure(CapabilitySwitches.PluginInstall, caller, "Installing or updating a plugin type is refused.");
        return InstallReleaseAsync(actorUserId, repositoryId, request, isAutoUpdate: false, cancellationToken, caller, approvesParkedUpdate: true, reviewed);
    }

    internal async Task<InstallPluginFromRepositoryResponse> InstallReleaseAsync(
        Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, bool isAutoUpdate, CancellationToken cancellationToken,
        CapabilityCaller caller = CapabilityCaller.Actor, bool approvesParkedUpdate = false,
        PluginGrantReading? grantRead = null)
    {
        using var autoUpdateAudit = isAutoUpdate ? Reeve.Infrastructure.Auditing.AutoUpdateAuditScope.Enter() : null;
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Version))
            throw new ArgumentException("version is required.", nameof(request));

        var attempt = await admission.OpenAsync(actorUserId, repositoryId, request, isAutoUpdate, caller, cancellationToken);
        using var deadline = new CancellationTokenSource(Deadline, time);
        attempt.Operation = await BeginAsync(attempt, isAutoUpdate || approvesParkedUpdate, deadline.Token);
        try
        {
            if (grantRead is not null)
                await EnsureGrantUnchangedAsync(attempt, grantRead, deadline.Token);

            var response = await RunAsync(attempt, deadline.Token);
            if (response.WorkloadUpdateIntentId is null)
            {
                await RetainAsync(attempt, response);
                await operations.DoneAsync(attempt.Operation.Id, CancellationToken.None);
            }

            return response;
        }
        catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
        {
            var overran = new PluginInstallFailedException(
                PluginInstallFailedException.InstallTimedOutReason,
                "The install did not finish within 10 minutes and was stopped. Nothing was changed. Try again.",
                exception);
            await CloseFailedAsync(attempt, overran);
            throw overran;
        }
        catch (Exception exception)
        {
            await CloseFailedAsync(attempt, exception);
            throw;
        }
    }

    private async Task<PluginOperation> BeginAsync(
        PluginInstallAttempt attempt, bool isSubscriptionAttempt, CancellationToken cancellationToken)
    {
        var typeId = attempt.Manifest.PluginTypeId;
        var installed = await db.FindInstallationAsync(typeId, cancellationToken);
        return await operations.BeginAsync(
            new PluginOperationStart(
                installed is null ? PluginOperationKind.Install : PluginOperationKind.Update,
                typeId, attempt.Repo.Id, installed?.InstalledVersion, attempt.Release.Version, attempt.ActorUserId, isSubscriptionAttempt),
            cancellationToken);
    }

    private async Task EnsureGrantUnchangedAsync(
        PluginInstallAttempt attempt, PluginGrantReading grantRead, CancellationToken cancellationToken)
    {
        var (repositoryId, typeId) = (attempt.Repo.Id, attempt.Manifest.PluginTypeId);
        await using var transaction = await PluginGrantWrites.LockAsync(db, typeId, cancellationToken);
        var stored = DeploymentGrantPrecedence.ForSource(
            await db.PluginGrants.AsNoTracking().Where(g => g.RepositoryId == repositoryId).ToListAsync(cancellationToken),
            repositoryId, typeId);
        if (PluginGrantReading.Of(stored) == grantRead)
            return;

        throw attempt.IsAutoUpdate
            ? new PluginInstallFailedException(
                PluginInstallFailedException.InstallInProgressReason,
                $"The permissions of '{typeId}' changed while its update was being prepared.")
            : new PluginInstallFailedException(
                AutoUpdateApprovedGrant.ApprovalOutdatedReason,
                $"The permissions of '{typeId}' changed while the approval was being applied. Review the update again.");
    }

    private async Task CloseFailedAsync(PluginInstallAttempt attempt, Exception exception)
    {
        if (await ContainerUpdateMayRunAsync(attempt))
        {
            logger.LogError(exception,
                "The install of plugin type '{PluginTypeId}' failed, but the update of its containers may have started; the plugin upkeep ends the operation.",
                attempt.Manifest.PluginTypeId);
            return;
        }

        var reason = exception switch
        {
            PluginInstallFailedException failed => failed.Reason,
            PluginInstallRequiresConfirmationException => RequiresConfirmationReason,
            _ => InstallFailedReason,
        };
        try
        {
            if (!await operations.FailAsync(attempt.Operation.Id, reason, exception.Message, CancellationToken.None))
            {
                logger.LogError(exception,
                    "Plugin type '{PluginTypeId}' is installed, but a later step of the install failed.", attempt.Manifest.PluginTypeId);
            }
        }
        catch (PluginOperationEndedException)
        {
        }
        catch (Exception fault)
        {
            logger.LogError(fault, "The failed install of plugin type '{PluginTypeId}' could not be recorded.", attempt.Manifest.PluginTypeId);
        }

        if (attempt.IntentIds.Count > 0)
        {
            await consentRefresh.RefreshAsync(attempt.Manifest.PluginTypeId, CancellationToken.None);
        }
    }

    private async Task<bool> ContainerUpdateMayRunAsync(PluginInstallAttempt attempt)
    {
        if (attempt.IntentIds.Count == 0)
        {
            return false;
        }

        try
        {
            return (await activeUpdates.IntentsAsync(attempt.IntentIds, CancellationToken.None)).Count > 0;
        }
        catch (Exception fault)
        {
            logger.LogError(fault, "Whether the containers of plugin type '{PluginTypeId}' are being updated could not be read.", attempt.Manifest.PluginTypeId);
            return true;
        }
    }

    private async Task RetainAsync(PluginInstallAttempt attempt, InstallPluginFromRepositoryResponse response)
    {
        if (string.IsNullOrWhiteSpace(attempt.VersionBefore)
            || response.HostUpgradeReason is not null
            || response.ArtifactRejectedReason is not null)
        {
            return;
        }

        var (repositoryId, typeId, version) = (attempt.Repo.Id, response.PluginTypeId, response.Version);
        if (artifactRetention is not null)
            await artifactRetention.ReclaimAsync(repositoryId, typeId, version, attempt.VersionBefore, CancellationToken.None);
    }

    private async Task<InstallPluginFromRepositoryResponse> RunAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        await admission.AdmitAsync(attempt, cancellationToken);
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        await AuditRefusalAsync(attempt, () => RefuseContainerSourceChangeAsync(attempt, cancellationToken));

        using var layerStaging = await AuditRefusalAsync(attempt, () => Task.FromResult(PluginLayerStaging.Create(Path.GetTempPath())));

        var staged = await staging.StageAsync(attempt, layerStaging, cancellationToken);
        await AuditRefusalAsync(attempt, () => downloader.PutInstalledArtifactAsync(release, staged.StagedPath, staged.OciLayerBlob, cancellationToken));
        await operations.EnterPoolAsync(attempt.Operation.Id, cancellationToken);
        await AuditRefusalAsync(attempt, () => poolCheck.EnsureAcceptedAsync(attempt, cancellationToken));

        if (attempt.InterceptForWorkloadUpdate)
            return await workloadUpdate.UpdateAsync(attempt, staged.Signature, cancellationToken);

        await activation.CommitAsync(
            attempt,
            token => configMerge.SaveAsync(
                attempt, commitToken => grantCommit.CommitAsync(attempt, staged.Signature, commitToken), token),
            cancellationToken);

        cancellationToken = CancellationToken.None;

        await grantCommit.AnnounceAsync(attempt, cancellationToken);

        var refusal = await activation.ActivateAsync(attempt, cancellationToken);

        await installCounts.TryIncrementInstallCountAsync(repo.Id, release.Version, cancellationToken);

        await auditWriter.WriteAsync(
            attempt.ReleaseEntry("plugin.install.succeeded", new
            {
                repo.Slug,
                release.Version,
                manifest.PluginTypeId,
            }),
            cancellationToken);

        return attempt.Response(
            hostUpgradeReason: refusal is { UpgradeHostCures: true } ? refusal.Problem : null,
            artifactRejectedReason: refusal is { UpgradeHostCures: false } ? refusal.Problem : null);
    }

    private async Task RefuseContainerSourceChangeAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        if (await activeUpdates.ContainerSourceAsync(attempt.Manifest.PluginTypeId, cancellationToken) is not { Length: > 0 } source
            || string.Equals(source, WorkloadInstallSource.Key(attempt.Repo.Id), StringComparison.OrdinalIgnoreCase)
            || !await admission.HasContainersAsync(attempt, cancellationToken))
        {
            return;
        }

        var running = Guid.TryParse(source, out var runningId)
            ? await db.PluginRepositories.AsNoTracking()
                .Where(repository => repository.Id == runningId)
                .Select(repository => repository.Slug)
                .FirstOrDefaultAsync(cancellationToken)
            : null;
        const string reinstall = "Delete the plugin's instances, uninstall it and install it";
        throw new PluginInstallFailedException(
            PluginInstallFailedException.ContainerSourceDiffersReason,
            running is null
                ? $"'{attempt.Manifest.PluginTypeId}' has running containers from a repository that was removed. {reinstall} again."
                : $"'{attempt.Manifest.PluginTypeId}' has running containers from repository '{running}'. {reinstall} "
                    + $"from '{attempt.Repo.Slug}', or update it from '{running}'.");
    }

    private Task AuditRefusalAsync(PluginInstallAttempt attempt, Func<Task> step) =>
        AuditRefusalAsync(attempt, async () =>
        {
            await step();
            return true;
        });

    private async Task<T> AuditRefusalAsync<T>(PluginInstallAttempt attempt, Func<Task<T>> step)
    {
        try
        {
            return await step();
        }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { attempt.Repo.Slug, attempt.Release.Version, reason = ex.Reason }),
                CancellationToken.None);
            throw;
        }
    }
}
