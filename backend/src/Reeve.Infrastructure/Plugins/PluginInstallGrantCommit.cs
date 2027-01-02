using Reeve.Infrastructure.BusinessEvents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Workloads.Consent;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstallGrantCommit(
    ReeveDbContext db,
    IDeploymentConsentStore consentStore,
    IAuditWriter auditWriter,
    IBusinessEvents events,
    ISystemClock clock,
    IClusterBus clusterBus,
    Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
    Reeve.Workloads.Abstractions.IWorkloadRequirementsService? workloadRequirements,
    ILogger<PluginRepositoryService> logger)
{
    public async Task CommitAsync(
        PluginInstallAttempt attempt, SignatureVerificationResult signature, CancellationToken cancellationToken)
    {
        await using var transaction = await PluginGrantWrites.LockAsync(db, attempt.Manifest.PluginTypeId, cancellationToken);
        var operation = await OpenOperationAsync(attempt, cancellationToken);
        var grant = await WriteGrantAsync(attempt, cancellationToken);
        await RecordInstallationAsync(attempt, signature, cancellationToken);
        await RecordConsentedProfileAsync(attempt, grant, cancellationToken);
        AssignPool(attempt);
        operation.Commit(clock.UtcNow);
        await SaveAsync(attempt, cancellationToken);
        await PluginGrantWrites.CommitAsync(transaction, cancellationToken);
    }

    public async Task OpenRolloutAsync(
        PluginInstallAttempt attempt,
        SignatureVerificationResult signature,
        IReadOnlyDictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements> required,
        CancellationToken cancellationToken)
    {
        var typeId = attempt.Manifest.PluginTypeId;
        await using var transaction = await PluginGrantWrites.LockAsync(db, typeId, cancellationToken);
        var operation = await OpenOperationAsync(attempt, cancellationToken);
        var recorded = (await RecordedGrantAsync(attempt, cancellationToken))?.ConsentedProfile;
        var consent = PluginCandidateConsent.AfterCommit(
            recorded, attempt.GrantedCodes, required,
            attempt.CandidateConsent?.AttachmentNames ?? WorkloadDeploymentConsent.NoAttachmentNames,
            onlyMissing: attempt.IsAutoUpdate);
        var (release, manifestJson) = (attempt.Release, attempt.Release.ManifestJson);
        operation.StartContainerUpdate(
            new PluginOperationCandidate(
                release.Version,
                signature.Status,
                signature.VerifyingPublicKeyMlDsa65,
                release.Sha256,
                manifestJson,
                [.. attempt.GrantedCodes],
                [.. attempt.GrantedDeviceTypes],
                [.. attempt.GrantedHosts],
                consent is null ? null : ConsentColumnJson.SerializeProfile(consent)),
            attempt.IntentIds,
            clock.UtcNow);
        AssignPool(attempt);
        await SaveAsync(attempt, cancellationToken);
        await PluginGrantWrites.CommitAsync(transaction, cancellationToken);
    }

    public Task PublishConsentChangedAsync(CancellationToken cancellationToken) =>
        clusterBus.PublishConsentChangedAsync(cancellationToken);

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
        await PublishConsentChangedAsync(cancellationToken);
    }

    private async Task<PluginOperation> OpenOperationAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken) =>
        await db.PluginOperations.SingleOrDefaultAsync(
            row => row.Id == attempt.Operation.Id && row.FinishedUtc == null, cancellationToken)
        ?? throw new PluginOperationEndedException();

    private void AssignPool(PluginInstallAttempt attempt)
    {
        if (attempt.PlacementPoolId is { } placementPoolId)
        {
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(attempt.Manifest.PluginTypeId, placementPoolId, clock.UtcNow));
        }
    }

    private async Task SaveAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.Any(entry => entry.Entity is PluginOperation))
        {
            throw new PluginOperationEndedException(ex);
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
    }

    private Task<PluginGrant?> GrantOfSourceAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken) =>
        OneGrantAsync(db.PluginGrants, attempt, cancellationToken);

    private Task<PluginGrant?> RecordedGrantAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken) =>
        OneGrantAsync(db.PluginGrants.AsNoTracking(), attempt, cancellationToken);

    private static async Task<PluginGrant?> OneGrantAsync(
        IQueryable<PluginGrant> grants, PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var (repositoryId, typeId) = (attempt.Repo.Id, attempt.Manifest.PluginTypeId);
        return DeploymentGrantPrecedence.ForSource(
            await grants.Where(g => g.RepositoryId == repositoryId && g.PluginTypeId == typeId).ToListAsync(cancellationToken),
            repositoryId, typeId);
    }

    private async Task<PluginGrant> WriteGrantAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var version = attempt.Release.Version;
        if (await GrantOfSourceAsync(attempt, cancellationToken) is not { } grant)
        {
            grant = new PluginGrant(
                attempt.Repo.Id, attempt.Manifest.PluginTypeId, attempt.GrantedCodes, attempt.GrantedDeviceTypes,
                attempt.GrantedHosts, clock.UtcNow, installedVersion: version);
            db.PluginGrants.Add(grant);
            return grant;
        }

        grant.SetGrants(attempt.GrantedCodes, attempt.GrantedDeviceTypes, attempt.GrantedHosts, clock.UtcNow);
        grant.SetInstalledVersion(version, clock.UtcNow);
        return grant;
    }

    private async Task RecordInstallationAsync(
        PluginInstallAttempt attempt, SignatureVerificationResult sigResult, CancellationToken cancellationToken)
    {
        var (repositoryId, release, manifest) = (attempt.Repo.Id, attempt.Release, attempt.Manifest);
        await PluginInstallationWriter.UpsertAsync(
            db, events, repositoryId, manifest.PluginTypeId, release.Version, attempt.ActorUserId, clock.UtcNow,
            cancellationToken, sigResult.Status, sigResult.VerifyingPublicKeyMlDsa65,
            release.Sha256, release.ManifestJson, auditWriter);
        await PluginInstallationWriter.RetireOtherGrantsAsync(db, repositoryId, manifest.PluginTypeId, cancellationToken);
    }

    private async Task RecordConsentedProfileAsync(
        PluginInstallAttempt attempt, PluginGrant grantForConsent, CancellationToken cancellationToken)
    {
        if (!WorkloadDeploymentConsent.ShouldRecordConsentedProfile(
                attempt.Manifest.Deployment is not null, attempt.InterceptForWorkloadUpdate, attempt.IsAutoUpdate,
                attempt.DeploymentRequiresApproval, grantForConsent))
            return;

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

    private static bool IsGrantIdentityConflict(DbUpdateException exception)
        => exception.InnerException is Npgsql.PostgresException { SqlState: "23505" } violation
            && violation.ConstraintName?.Contains("plugin_grants", StringComparison.Ordinal) == true;
}
