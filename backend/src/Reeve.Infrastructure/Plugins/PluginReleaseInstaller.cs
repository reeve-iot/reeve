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
    IActivePluginUpdates activeUpdates)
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

    internal async Task<InstallPluginFromRepositoryResponse> InstallReleaseAsync(
        Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, bool isAutoUpdate, CancellationToken cancellationToken,
        CapabilityCaller caller = CapabilityCaller.Actor)
    {
        using var autoUpdateAudit = isAutoUpdate ? Reeve.Infrastructure.Auditing.AutoUpdateAuditScope.Enter() : null;
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Version))
            throw new ArgumentException("version is required.", nameof(request));

        var attempt = await admission.OpenAsync(actorUserId, repositoryId, request, isAutoUpdate, caller, cancellationToken);
        using var deadline = new CancellationTokenSource(Deadline, time);
        attempt.Operation = await BeginAsync(attempt, deadline.Token);
        try
        {
            var response = await RunAsync(attempt, deadline.Token);
            if (response.WorkloadUpdateIntentId is { } intentId)
            {
                await LeaveToUpkeepAsync(attempt, intentId);
                return response;
            }

            await RetainAsync(attempt, response);
            await operations.DoneAsync(attempt.Operation.Id, CancellationToken.None);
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

    private async Task<PluginOperation> BeginAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var typeId = attempt.Manifest.PluginTypeId;
        var installed = PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken), typeId);
        return await operations.BeginAsync(
            new PluginOperationStart(
                installed is null ? PluginOperationKind.Install : PluginOperationKind.Update,
                typeId, attempt.Repo.Id, installed?.InstalledVersion, attempt.Release.Version, attempt.ActorUserId),
            cancellationToken);
    }

    private async Task CloseFailedAsync(PluginInstallAttempt attempt, Exception exception)
    {
        if (await ContainerUpdateMayRunAsync(attempt))
        {
            logger.LogError(exception,
                "The install of plugin type '{PluginTypeId}' failed, but the update of its containers may have started; the plugin upkeep ends the operation.",
                attempt.Manifest.PluginTypeId);
            await LeaveToUpkeepAsync(attempt, workloadUpdateIntentId: null);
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
            await operations.FailAsync(attempt.Operation.Id, reason, exception.Message, CancellationToken.None);
        }
        catch (PluginOperationEndedException)
        {
        }
        catch (Exception fault)
        {
            logger.LogError(fault, "The failed install of plugin type '{PluginTypeId}' could not be recorded.", attempt.Manifest.PluginTypeId);
        }
    }

    private async Task<bool> ContainerUpdateMayRunAsync(PluginInstallAttempt attempt)
    {
        if (!attempt.InterceptForWorkloadUpdate)
        {
            return false;
        }

        try
        {
            return await activeUpdates.RolloutStartedAsync(
                attempt.Manifest.PluginTypeId, attempt.Release.Version, attempt.Operation.StartedUtc, CancellationToken.None);
        }
        catch (Exception fault)
        {
            logger.LogError(fault, "Whether the containers of plugin type '{PluginTypeId}' are being updated could not be read.", attempt.Manifest.PluginTypeId);
            return true;
        }
    }

    private async Task LeaveToUpkeepAsync(PluginInstallAttempt attempt, Guid? workloadUpdateIntentId)
    {
        try
        {
            await operations.AwaitContainersAsync(attempt.Operation.Id, workloadUpdateIntentId, CancellationToken.None);
        }
        catch (PluginOperationEndedException)
        {
        }
        catch (Exception fault)
        {
            logger.LogError(fault, "The wait for the containers of plugin type '{PluginTypeId}' could not be recorded.", attempt.Manifest.PluginTypeId);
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

        using var layerStaging = await AuditRefusalAsync(attempt, () => Task.FromResult(PluginLayerStaging.Create(Path.GetTempPath())));

        var staged = await staging.StageAsync(attempt, layerStaging, cancellationToken);
        await AuditRefusalAsync(attempt, () => downloader.PutInstalledArtifactAsync(release, staged.StagedPath, staged.OciLayerBlob, cancellationToken));
        await operations.EnterPoolAsync(attempt.Operation.Id, cancellationToken);
        await AuditRefusalAsync(attempt, () => poolCheck.EnsureAcceptedAsync(attempt, cancellationToken));

        var committed = await configMerge.SaveAsync(
            attempt, token => grantCommit.CommitAsync(attempt, staged.Signature, token), cancellationToken);

        cancellationToken = CancellationToken.None;

        await grantCommit.AnnounceAsync(attempt, cancellationToken);

        if (attempt.InterceptForWorkloadUpdate)
            return await workloadUpdate.StageAsync(attempt, committed, cancellationToken);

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
