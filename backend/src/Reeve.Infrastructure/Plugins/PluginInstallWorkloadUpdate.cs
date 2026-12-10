using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions.Update;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstallWorkloadUpdate(
    ReeveDbContext db,
    IAuditWriter auditWriter,
    IActivePluginUpdates activeUpdates,
    ILogger<PluginRepositoryService> logger,
    PluginInstallWorkloadGates workloadGates,
    PluginWorkloadUpdateStager stager,
    PluginInstallCounts installCounts)
{
    public async Task<InstallPluginFromRepositoryResponse> StageAsync(
        PluginInstallAttempt attempt, CommittedPluginGrant committed, CancellationToken cancellationToken)
    {
        InstallPluginFromRepositoryResponse staged;
        try
        {
            staged = await StageInterceptedUpdateAsync(attempt, committed.Grant, cancellationToken);
        }
        catch (Exception ex) when (committed.BeforeStagedUpdate is not null && ex is not PluginOperationAbandonedException)
        {
            await UndoStagedGrantAsync(attempt, committed.Grant, committed.BeforeStagedUpdate);
            throw;
        }

        if (staged.WorkloadUpdateIntentId is null && committed.BeforeStagedUpdate is not null)
            await UndoStagedGrantAsync(attempt, committed.Grant, committed.BeforeStagedUpdate);

        return staged;
    }

    private Task UndoStagedGrantAsync(PluginInstallAttempt attempt, PluginGrant grant, PluginGrantBeforeStagedUpdate before)
        => StagedUpdateGrant.UndoUnlessStartedAsync(grant, before, activeUpdates,
            ct => db.SaveChangesAsync(ct),
            auditWriter, attempt.ActorUserId, attempt.Release.Version, logger);

    private async Task<InstallPluginFromRepositoryResponse> StageInterceptedUpdateAsync(
        PluginInstallAttempt attempt, PluginGrant grantForConsent, CancellationToken cancellationToken)
    {
        var updatedInstance = attempt.TargetHasWorkloads
            ? attempt.TargetInstance!
            : attempt.InstancesWithWorkloads.FirstOrDefault() ?? throw new InvalidOperationException(
            "A deployment-bearing update was intercepted, but no instance of the plugin type has workloads.");

        await installCounts.IncrementInstallCountAsync(attempt.Repo.Id, attempt.Release.Version, cancellationToken);

        var operatorParameters = attempt.TargetHasWorkloads
            ? WorkloadDeploymentParameters.CanonicalDeploymentParameters(attempt.Request.DeploymentParameters)
            : null;
        var adoptedResourceWorkloadIds = attempt.TargetHasWorkloads
            ? attempt.Request.AdoptDeclaredResourceWorkloadIds
            : null;
        var cohortMembers = attempt.InstancesWithWorkloads
            .OrderBy(instance => instance.Id == updatedInstance.Id ? 0 : 1)
            .ToArray();
        var request = new StagingRequest(updatedInstance, grantForConsent, operatorParameters, adoptedResourceWorkloadIds);
        var outcome = cohortMembers.Length > 1
            ? await StageCohortAsync(attempt, request, cohortMembers, cancellationToken)
            : await StageSingleAsync(attempt, request, cancellationToken);
        if (outcome is not var (judged, staging))
            return attempt.Response();

        return await ConcludeAsync(attempt, request, judged, staging, singleMember: cohortMembers.Length == 1, cancellationToken);
    }

    private async Task<(JudgedWorkloadUpdate Judged, UpdateStaging Staging)?> StageCohortAsync(
        PluginInstallAttempt attempt, StagingRequest request, PluginInstance[] cohortMembers, CancellationToken cancellationToken)
    {
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        var memberJudgements = new List<(PluginInstance Instance, JudgedWorkloadUpdate Judged,
            IReadOnlyDictionary<string, string?>? Parameters, IReadOnlyList<string>? Adoptions)>();
        foreach (var member in cohortMembers)
        {
            var isClickedMember = member.Id == request.UpdatedInstance.Id;
            var parameters = isClickedMember ? request.OperatorParameters : null;
            var adoptions = isClickedMember ? request.AdoptedResourceWorkloadIds : null;
            var memberJudged = await stager.JudgeWorkloadUpdateAsync(
                attempt.ActorUserId, repo, release, manifest, member, request.Grant, parameters,
                adoptions, attempt.IsAutoUpdate, cancellationToken, joinTypeRequirements: false);
            if (memberJudged is null)
                return null;

            memberJudgements.Add((member, memberJudged, parameters, adoptions));
        }

        var combinedRequirements = TypeWorkloadRequirementsJoin.JoinJudgedMembers(
            memberJudgements.Select(member => member.Judged.Required).ToArray(),
            manifest.PluginTypeId, logger);
        var judged = memberJudgements[0].Judged with { Required = combinedRequirements };
        var staging = await stager.InitiateWorkloadUpdateCohortAsync(
            attempt.ActorUserId, repo, release, repo.Id, manifest.PluginTypeId, release.Version, request.UpdatedInstance.Id,
            memberJudgements, request.OperatorParameters, request.AdoptedResourceWorkloadIds, request.Grant, judged.Required,
            attempt.CandidateConsent?.AttachmentNames ?? WorkloadDeploymentConsent.NoAttachmentNames, attempt.IsAutoUpdate, cancellationToken);
        return (judged, staging);
    }

    private async Task<(JudgedWorkloadUpdate Judged, UpdateStaging Staging)?> StageSingleAsync(
        PluginInstallAttempt attempt, StagingRequest request, CancellationToken cancellationToken)
    {
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        var judged = await stager.JudgeWorkloadUpdateAsync(
            attempt.ActorUserId, repo, release, manifest, request.UpdatedInstance, request.Grant, request.OperatorParameters,
            request.AdoptedResourceWorkloadIds, attempt.IsAutoUpdate, cancellationToken);
        if (judged is null)
            return null;

        var staging = await stager.InitiateWorkloadUpdateAsync(
            attempt.ActorUserId, repo.Id, manifest.PluginTypeId, release.Version, request.UpdatedInstance.Id, judged,
            request.OperatorParameters, request.AdoptedResourceWorkloadIds, attempt.IsAutoUpdate,
            attempt.InstancesWithWorkloads.Select(instance => instance.Id).ToArray(), cancellationToken);
        return (judged, staging);
    }

    private async Task<InstallPluginFromRepositoryResponse> ConcludeAsync(
        PluginInstallAttempt attempt, StagingRequest request, JudgedWorkloadUpdate judged, UpdateStaging staging,
        bool singleMember, CancellationToken cancellationToken)
    {
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        var updatedInstanceId = request.UpdatedInstance.Id;
        if (staging.Answer == UpdateStagingAnswer.AlreadyInstalled)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(attempt.ActorUserId, "plugin.install.already_installed", PluginRepositoryService.PluginInstanceEntityType, updatedInstanceId, new
                {
                    repo.Slug,
                    release.Version,
                    manifest.PluginTypeId,
                    isAutoUpdate = attempt.IsAutoUpdate,
                }),
                cancellationToken);

            return attempt.Response();
        }

        var initiation = await RefuseUnstartedAsync(attempt, staging, cancellationToken);
        var started = initiation.Outcome == WorkloadUpdateInitiationOutcome.Started;

        if (singleMember && started)
        {
            await stager.RecordUpdateConsentAsync(request.Grant, judged.Required, attempt.CandidateConsent?.AttachmentNames ?? WorkloadDeploymentConsent.NoAttachmentNames, onlyMissing: attempt.IsAutoUpdate, cancellationToken);
        }

        if (started && attempt.WorkloadBindingChanges.Length > 0)
            await workloadGates.AuditWorkloadBindingChangesAsync(attempt.ActorUserId, updatedInstanceId, attempt.WorkloadBindingChanges, cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(attempt.ActorUserId, "plugin.update.workload_intent_started", PluginRepositoryService.PluginInstanceEntityType, updatedInstanceId, new
            {
                repo.Slug,
                release.Version,
                manifest.PluginTypeId,
                isAutoUpdate = attempt.IsAutoUpdate,
                outcome = initiation.Outcome.ToString(),
                intentId = initiation.IntentId,
            }),
            cancellationToken);

        PluginWorkloadUpdateStager.LogDeploymentUpdateRouted(
            logger,
            manifest.PluginTypeId,
            release.Version,
            updatedInstanceId,
            attempt.IsAutoUpdate,
            initiation.Outcome,
            initiation.IntentId);

        return attempt.Response(workloadUpdateIntentId: initiation.IntentId);
    }

    private async Task<WorkloadUpdateInitiationResult> RefuseUnstartedAsync(
        PluginInstallAttempt attempt, UpdateStaging staging, CancellationToken cancellationToken)
    {
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        if (PluginWorkloadUpdateStager.RefusalFor(staging, manifest.PluginTypeId, release.Version) is { } refusal)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { repo.Slug, release.Version, manifest.PluginTypeId, reason = refusal.Reason, answer = staging.Answer.ToString() }),
                cancellationToken);
            throw refusal;
        }

        var initiation = staging.Initiation!;

        if (initiation.Outcome == WorkloadUpdateInitiationOutcome.AlreadyInProgress
            && initiation.SubmittedParametersDiffer)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { repo.Slug, release.Version, manifest.PluginTypeId, reason = PluginRepositoryService.UpdateAlreadyInProgressReason }),
                cancellationToken);

            throw new PluginInstallFailedException(
                PluginRepositoryService.UpdateAlreadyInProgressReason,
                "An update of this plugin is already running with different deployment parameters. Wait for it to "
                + "finish, or abandon it before its roll starts, before submitting new parameter values. If its roll is "
                + "halted, the roll has to be retried or given up first, and the update has to end after that.");
        }

        if (initiation.Outcome is not (WorkloadUpdateInitiationOutcome.Refused or WorkloadUpdateInitiationOutcome.PreconditionFailed))
            return initiation;

        var failedReason = initiation.Outcome == WorkloadUpdateInitiationOutcome.Refused
            ? PluginRepositoryService.WorkloadUpdateRefusedReason
            : PluginRepositoryService.DeploymentInfeasibleReason;
        await auditWriter.WriteAsync(
            attempt.Failed(new { repo.Slug, release.Version, manifest.PluginTypeId, reason = failedReason }),
            cancellationToken);

        throw new PluginInstallFailedException(
            failedReason,
            initiation.RefusalMessage ?? "The candidate release cannot be applied to the installed deployment.");
    }

    private sealed record StagingRequest(
        PluginInstance UpdatedInstance,
        PluginGrant Grant,
        IReadOnlyDictionary<string, string?>? OperatorParameters,
        IReadOnlyList<string>? AdoptedResourceWorkloadIds);
}
