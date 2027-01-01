using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions.Update;
using Microsoft.EntityFrameworkCore;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstallWorkloadUpdate(
    ReeveDbContext db,
    IAuditWriter auditWriter,
    ILogger<PluginRepositoryService> logger,
    PluginInstallWorkloadGates workloadGates,
    PluginWorkloadUpdateStager stager,
    PluginInstallCounts installCounts,
    PluginInstallGrantCommit grantCommit,
    PluginInstanceConfigMerge configMerge)
{
    public async Task<InstallPluginFromRepositoryResponse> UpdateAsync(
        PluginInstallAttempt attempt, SignatureVerificationResult signature, CancellationToken cancellationToken)
    {
        var updatedInstance = attempt.TargetHasWorkloads
            ? attempt.TargetInstance!
            : attempt.InstancesWithWorkloads.FirstOrDefault() ?? throw new InvalidOperationException(
            "A deployment-bearing update was intercepted, but no instance of the plugin type has workloads.");
        var request = new StagingRequest(
            updatedInstance,
            [.. attempt.InstancesWithWorkloads.OrderBy(instance => instance.Id == updatedInstance.Id ? 0 : 1)],
            attempt.TargetHasWorkloads
                ? WorkloadDeploymentParameters.CanonicalDeploymentParameters(attempt.Request.DeploymentParameters)
                : null,
            attempt.TargetHasWorkloads ? attempt.Request.AdoptDeclaredResourceWorkloadIds : null);

        await stager.RefuseDeletedInstanceAsync(updatedInstance.Id, cancellationToken);
        await stager.EnsurePreparedWorkloadMembersUnchangedAsync(
            attempt.Manifest.PluginTypeId, request.Members.Select(member => member.Id).ToArray(), cancellationToken);
        if (await stager.LandedAnswerAsync(
                attempt.Repo.Id, attempt.Manifest.PluginTypeId, attempt.Release.Version, updatedInstance.Id,
                request.Members.Select(member => member.Id).ToArray(), request.OperatorParameters,
                request.AdoptedResourceWorkloadIds, cancellationToken) is { } landed)
        {
            return await LandedAsync(attempt, request, landed, cancellationToken);
        }

        await RefuseWithoutDeployPermissionAsync(attempt, cancellationToken);

        if (await JudgeAsync(attempt, request, cancellationToken) is not { } judgement)
            return attempt.Response();

        attempt.IntentIds = [.. request.Members.Select(_ => Guid.NewGuid())];
        await configMerge.SaveAsync(
            attempt,
            token => grantCommit.OpenRolloutAsync(attempt, signature, judgement.Required, token),
            cancellationToken);

        cancellationToken = CancellationToken.None;
        await grantCommit.PublishConsentChangedAsync(cancellationToken);

        var initiation = request.Members.Count > 1
            ? await stager.InitiateWorkloadUpdateCohortAsync(
                attempt.ActorUserId, attempt.Release.Version, judgement.Members, attempt.IntentIds,
                cancellationToken)
            : await stager.InitiateWorkloadUpdateAsync(
                attempt.ActorUserId, attempt.Release.Version, updatedInstance.Id, attempt.IntentIds[0], judgement.Members[0].Judged,
                request.OperatorParameters, request.AdoptedResourceWorkloadIds, cancellationToken);

        return await ConcludeAsync(attempt, updatedInstance.Id, initiation, cancellationToken);
    }

    private async Task RefuseWithoutDeployPermissionAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        if (attempt.GrantedCodes.Contains(DeploymentGrantPrecedence.DeployCode, StringComparer.Ordinal))
        {
            return;
        }

        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        var reason = PluginRepositoryService.WorkloadUpdateRefusedReason;
        await auditWriter.WriteAsync(
            attempt.Failed(new { repo.Slug, release.Version, manifest.PluginTypeId, reason }), cancellationToken);
        throw new PluginInstallFailedException(
            reason,
            $"'{manifest.PluginTypeId}' {release.Version} runs containers, which needs the permission "
            + $"{DeploymentGrantPrecedence.DeployCode}. Install the version again and grant it.");
    }

    private async Task<Judgement?> JudgeAsync(
        PluginInstallAttempt attempt, StagingRequest request, CancellationToken cancellationToken)
    {
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        var single = request.Members.Count == 1;
        var consented = await ConsentedBeforeUpdateAsync(attempt, cancellationToken);
        var members = new List<PluginUpdateMember>();
        foreach (var member in request.Members)
        {
            var isClickedMember = member.Id == request.UpdatedInstance.Id;
            var parameters = isClickedMember ? request.OperatorParameters : null;
            var adoptions = isClickedMember ? request.AdoptedResourceWorkloadIds : null;
            var judged = await stager.JudgeWorkloadUpdateAsync(
                attempt.ActorUserId, repo, release, manifest, member, consented, parameters, adoptions,
                attempt.IsAutoUpdate, cancellationToken, joinTypeRequirements: single);
            if (judged is null)
                return null;

            members.Add(new PluginUpdateMember(member, judged, parameters, adoptions));
        }

        return new Judgement(
            members,
            single
                ? members[0].Judged.Required
                : TypeWorkloadRequirementsJoin.JoinJudgedMembers(
                    members.Select(member => member.Judged.Required).ToArray(), manifest.PluginTypeId, logger));
    }

    private async Task<Reeve.Domain.Workloads.ConsentedDeploymentProfile?> ConsentedBeforeUpdateAsync(
        PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var (repositoryId, typeId) = (attempt.Repo.Id, attempt.Manifest.PluginTypeId);
        return DeploymentGrantPrecedence.ForSource(
            await db.PluginGrants.AsNoTracking()
                .Where(grant => grant.RepositoryId == repositoryId && grant.PluginTypeId == typeId)
                .ToListAsync(cancellationToken),
            repositoryId, typeId)?.ConsentedProfile;
    }

    private async Task<InstallPluginFromRepositoryResponse> LandedAsync(
        PluginInstallAttempt attempt, StagingRequest request, UpdateStagingAnswer landed, CancellationToken cancellationToken)
    {
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        if (PluginWorkloadUpdateStager.RefusalFor(landed, manifest.PluginTypeId, release.Version) is { } refusal)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { repo.Slug, release.Version, manifest.PluginTypeId, reason = refusal.Reason, answer = landed.ToString() }),
                cancellationToken);
            throw refusal;
        }

        await configMerge.SaveAsync(attempt, _ => Task.CompletedTask, cancellationToken);
        await installCounts.TryIncrementInstallCountAsync(repo.Id, release.Version, cancellationToken);
        await auditWriter.WriteAsync(
            new AuditEntry(attempt.ActorUserId, "plugin.install.already_installed", PluginRepositoryService.PluginInstanceEntityType, request.UpdatedInstance.Id, new
            {
                repo.Slug,
                release.Version,
                manifest.PluginTypeId,
                isAutoUpdate = attempt.IsAutoUpdate,
            }),
            cancellationToken);

        return attempt.Response();
    }

    private async Task<InstallPluginFromRepositoryResponse> ConcludeAsync(
        PluginInstallAttempt attempt, Guid updatedInstanceId, WorkloadUpdateInitiationResult initiation,
        CancellationToken cancellationToken)
    {
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        if (Refusal(initiation) is { } refusal)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { repo.Slug, release.Version, manifest.PluginTypeId, reason = refusal.Reason }),
                cancellationToken);
            throw refusal;
        }

        await installCounts.TryIncrementInstallCountAsync(repo.Id, release.Version, cancellationToken);

        if (attempt.WorkloadBindingChanges.Length > 0)
            await workloadGates.AuditWorkloadBindingChangesAsync(attempt.ActorUserId, updatedInstanceId, attempt.WorkloadBindingChanges, cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(attempt.ActorUserId, "plugin.update.workload_intent_started", PluginRepositoryService.PluginInstanceEntityType, updatedInstanceId, new
            {
                repo.Slug,
                release.Version,
                manifest.PluginTypeId,
                isAutoUpdate = attempt.IsAutoUpdate,
                outcome = initiation.Outcome.ToString(),
                intentId = attempt.IntentIds[0],
            }),
            cancellationToken);

        PluginWorkloadUpdateStager.LogDeploymentUpdateRouted(
            logger,
            manifest.PluginTypeId,
            release.Version,
            updatedInstanceId,
            attempt.IsAutoUpdate,
            initiation.Outcome,
            attempt.IntentIds[0]);

        return attempt.Response(workloadUpdateIntentId: attempt.IntentIds[0]);
    }

    private static PluginInstallFailedException? Refusal(WorkloadUpdateInitiationResult initiation) => initiation.Outcome switch
    {
        WorkloadUpdateInitiationOutcome.Started => null,
        WorkloadUpdateInitiationOutcome.AlreadyInProgress => new PluginInstallFailedException(
            PluginRepositoryService.UpdateAlreadyInProgressReason,
            initiation.SubmittedParametersDiffer
                ? "An update of this plugin is already running with different deployment parameters. Wait for it to "
                    + "finish, or abandon it, before submitting new parameter values."
                : "An update of this plugin is already running. Wait for it to finish, or abandon it, before retrying."),
        WorkloadUpdateInitiationOutcome.Refused => new PluginInstallFailedException(
            PluginRepositoryService.WorkloadUpdateRefusedReason, RefusalText(initiation)),
        WorkloadUpdateInitiationOutcome.PreconditionFailed => new PluginInstallFailedException(
            PluginRepositoryService.DeploymentInfeasibleReason, RefusalText(initiation)),
        _ => throw new InvalidOperationException($"Unknown update initiation outcome {initiation.Outcome}."),
    };

    private static string RefusalText(WorkloadUpdateInitiationResult initiation) =>
        initiation.RefusalMessage ?? "The candidate release cannot be applied to the installed deployment.";

    private sealed record StagingRequest(
        PluginInstance UpdatedInstance,
        IReadOnlyList<PluginInstance> Members,
        IReadOnlyDictionary<string, string?>? OperatorParameters,
        IReadOnlyList<string>? AdoptedResourceWorkloadIds);

    private sealed record Judgement(
        IReadOnlyList<PluginUpdateMember> Members,
        IReadOnlyDictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements> Required);
}
