using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Consent;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstallGrantCommit(
    ReeveDbContext db,
    IDeploymentConsentStore consentStore,
    IAuditWriter auditWriter,
    ISystemClock clock,
    IClusterBus clusterBus,
    Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
    Reeve.Workloads.Abstractions.IWorkloadRequirementsService? workloadRequirements,
    ILogger<PluginRepositoryService> logger)
{
    public async Task<CommittedPluginGrant> CommitAsync(
        PluginInstallAttempt attempt, SignatureVerificationResult signature, CancellationToken cancellationToken)
    {
        var committed = await StageGrantAsync(attempt, cancellationToken);
        await RecordInstallationAsync(attempt, signature, cancellationToken);
        await RecordConsentedProfileAsync(attempt, committed.Grant, cancellationToken);
        if (attempt.PlacementPoolId is { } placementPoolId)
        {
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(attempt.Manifest.PluginTypeId, placementPoolId, clock.UtcNow));
        }
        else if (attempt.IsWasm)
        {
            await ReleaseWasmPlacementAsync(attempt.Manifest.PluginTypeId, attempt.ActorUserId, cancellationToken);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsGrantIdentityConflict(ex))
        {
            throw new PluginInstallFailedException(
                PluginRepositoryService.InstallInProgressReason,
                $"Another install of '{attempt.Manifest.PluginTypeId}' committed its grant first. Nothing was granted here — try again.",
                ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23503" } violation
            && violation.TableName == "plugin_pool_assignments")
        {
            throw new PluginInstallFailedException(
                PluginInstallFailedException.InstallPoolUnknownReason,
                $"The pool '{attempt.PlacementPoolId}' was deleted while the install ran. Nothing was installed here; choose another pool and try again.",
                ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" } violation
            && violation.TableName == "plugin_pool_assignments")
        {
            throw new PluginInstallFailedException(
                PluginRepositoryService.InstallInProgressReason,
                $"Another change placed '{attempt.Manifest.PluginTypeId}' in a pool first. Nothing was installed here; try again.",
                ex);
        }

        return committed;
    }

    private async Task ReleaseWasmPlacementAsync(string pluginTypeId, Guid actorUserId, CancellationToken cancellationToken)
    {
        var placed = await db.PluginPoolAssignments.Where(assignment => assignment.PluginTypeId == pluginTypeId).ToListAsync(cancellationToken);
        foreach (var assignment in placed)
        {
            db.PluginPoolAssignments.Remove(assignment);
            db.AuditEntries.Add(Auditing.AuditWriter.Entity(
                new Reeve.Application.Auditing.AuditEntry(actorUserId, Pools.PluginPoolService.AssignedAuditEvent, nameof(PluginPoolAssignment), null,
                    new { pluginTypeId, fromPoolId = assignment.PoolId, toPoolId = (string?)null }), clock.UtcNow));
        }
    }

    public async Task AnnounceAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        await auditWriter.WriteAsync(
            attempt.ReleaseEntry("plugin.permissions.granted", new
            {
                attempt.Repo.Slug,
                attempt.Release.Version,
                attempt.Manifest.PluginTypeId,
                grantedCodes = attempt.GrantedCodes,
                grantedDeviceTypes = attempt.GrantedDeviceTypes,
                grantedHosts = attempt.GrantedHosts,
            }),
            cancellationToken);
        await clusterBus.PublishAsync(
            ClusterChannels.WorkloadReconcileRequest,
            new Reeve.Workloads.Abstractions.WorkloadReconcileRequestMessage(
                InstanceId: null, Reason: "ConsentChanged"),
            cancellationToken);
    }

    private async Task<CommittedPluginGrant> StageGrantAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var (repositoryId, release, manifest) = (attempt.Repo.Id, attempt.Release, attempt.Manifest);
        var existingGrant = DeploymentGrantPrecedence.ForSource(
            await db.PluginGrants.Where(g => g.RepositoryId == repositoryId).ToListAsync(cancellationToken),
            repositoryId, manifest.PluginTypeId);

        if (existingGrant is null)
        {
            var freshGrant = new PluginGrant(
                repositoryId, manifest.PluginTypeId, attempt.GrantedCodes, attempt.GrantedDeviceTypes, attempt.GrantedHosts, clock.UtcNow,
                installedVersion: attempt.InterceptForWorkloadUpdate ? null : release.Version);
            db.PluginGrants.Add(freshGrant);
            return new CommittedPluginGrant(freshGrant, null);
        }

        if (attempt.InterceptForWorkloadUpdate)
        {
            var grantBeforeStagedUpdate = existingGrant.SetGrantsForUpdate(
                attempt.GrantedCodes, attempt.GrantedDeviceTypes, attempt.GrantedHosts, release.Version, clock.UtcNow);
            return new CommittedPluginGrant(existingGrant, grantBeforeStagedUpdate);
        }

        existingGrant.SetGrants(attempt.GrantedCodes, attempt.GrantedDeviceTypes, attempt.GrantedHosts, clock.UtcNow);
        existingGrant.SetInstalledVersion(release.Version, clock.UtcNow);
        return new CommittedPluginGrant(existingGrant, null);
    }

    private async Task RecordInstallationAsync(
        PluginInstallAttempt attempt, SignatureVerificationResult sigResult, CancellationToken cancellationToken)
    {
        var (repositoryId, release, manifest) = (attempt.Repo.Id, attempt.Release, attempt.Manifest);
        if (attempt.InterceptForWorkloadUpdate)
        {
            await PluginInstallationWriter.StageVerdictAsync(
                db, repositoryId, manifest.PluginTypeId, release.Version,
                sigResult.Status, sigResult.VerifyingPublicKeyMlDsa65, cancellationToken);
            return;
        }

        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, manifest.PluginTypeId, release.Version, attempt.ActorUserId, clock.UtcNow,
            cancellationToken, sigResult.Status, sigResult.VerifyingPublicKeyMlDsa65,
            release.Sha256, release.ManifestJson, auditWriter);
        await PluginInstallationWriter.RetireOtherSourcesAsync(db, repositoryId, manifest.PluginTypeId, cancellationToken);
    }

    private async Task RecordConsentedProfileAsync(
        PluginInstallAttempt attempt, PluginGrant grantForConsent, CancellationToken cancellationToken)
    {
        if (!WorkloadDeploymentConsent.ShouldRecordConsentedProfile(
                attempt.Manifest.Deployment is not null, attempt.InterceptForWorkloadUpdate, attempt.IsAutoUpdate,
                attempt.DeploymentRequiresApproval, grantForConsent))
            return;

        try
        {
            var candidateConsent = attempt.CandidateConsent!;
            var recordedConsent = await consentStore.GetProfileAsync(
                grantForConsent.RepositoryId, grantForConsent.PluginTypeId, cancellationToken);
            var recordable = workloadRequirements is null
                ? candidateConsent.Workloads
                : await SiblingConsentJoin.RecordableAsync(
                    candidateConsent.Workloads, recordedConsent?.Workloads,
                    attempt.TypeInstances.Where(other => other.Id != attempt.TargetInstance?.Id).Select(other => other.Id).ToArray(),
                    workloadInstanceRepository, workloadRequirements, logger, cancellationToken);
            await consentStore.SetProfileAsync(
                grantForConsent.RepositoryId, grantForConsent.PluginTypeId,
                candidateConsent with { Workloads = recordable },
                clock.UtcNow, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Recording the consented deployment profile for plugin type '{PluginTypeId}' failed (best-effort); the grant keeps whatever profile it already had, so any workload that one does not cover is not deployed.",
                attempt.Manifest.PluginTypeId);
        }
    }

    private static bool IsGrantIdentityConflict(DbUpdateException exception)
        => exception.InnerException is Npgsql.PostgresException { SqlState: "23505" } violation
            && violation.ConstraintName?.Contains("plugin_grants", StringComparison.Ordinal) == true;
}
