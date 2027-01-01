using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Secrets;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins;

internal sealed record JudgedWorkloadUpdate(
    Reeve.Workloads.Abstractions.WorkloadWritePrecondition Precondition,
    IReadOnlyDictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements> Required);

internal enum UpdateStagingAnswer
{
    AlreadyInstalled,
    InstalledButParametersNotApplied,
}

internal sealed record PluginUpdateMember(
    PluginInstance Instance,
    JudgedWorkloadUpdate Judged,
    IReadOnlyDictionary<string, string?>? Parameters,
    IReadOnlyList<string>? Adoptions);

internal sealed partial class PluginWorkloadUpdateStager(
    ReeveDbContext db,
    IAuditWriter auditWriter,
    Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator workloadUpdateInitiator,
    Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
    Reeve.Workloads.Core.WorkloadParameterSecretCodec workloadParameterSecretCodec,
    ILogger<PluginRepositoryService> logger,
    Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder attachmentPins,
    IActivePluginUpdates activeUpdates,
    Reeve.Workloads.Abstractions.IWorkloadRequirementsService? workloadRequirements,
    Reeve.Infrastructure.Workloads.Update.IWorkloadUpdateReviewService? updateReview,
    Reeve.Infrastructure.Workloads.Update.IWorkloadAutoUpdateParkStore? autoUpdatePark)
{
    internal async Task<JudgedWorkloadUpdate?> JudgeWorkloadUpdateAsync(
        Guid actorUserId,
        PluginRepository repo,
        PluginRepositoryRelease release,
        ManifestDocument manifest,
        PluginInstance instance,
        Reeve.Domain.Workloads.ConsentedDeploymentProfile? consented,
        IReadOnlyDictionary<string, string?>? operatorParameters,
        IReadOnlyCollection<string>? adoptDeclaredResourceWorkloadIds,
        bool isAutoUpdate,
        CancellationToken cancellationToken,
        bool joinTypeRequirements = true)
    {
        if (isAutoUpdate
            && await ParkedForApprovalAsync(actorUserId, repo.Slug, release.Version, manifest.PluginTypeId, instance.Id,
                manifest.Deployment, cancellationToken))
        {
            return null;
        }

        var read = workloadRequirements is null
            ? null
            : await workloadRequirements.ForUpdateAsync(
                instance.Id, release.Version, operatorParameters, adoptDeclaredResourceWorkloadIds, cancellationToken);
        if (read is not { Status: Reeve.Workloads.Abstractions.WorkloadRequirementsStatus.Found, Read: { } judged })
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, manifest.PluginTypeId, reason = PluginRepositoryService.DeploymentInfeasibleReason }),
                cancellationToken);
            throw new PluginInstallFailedException(
                PluginRepositoryService.DeploymentInfeasibleReason,
                read?.Message ?? "The requirements of this update could not be read, so it was not staged.");
        }

        var joinedRequired = joinTypeRequirements
            ? await ReadTypeRequirementsAsync(manifest.PluginTypeId, instance.Id, release.Version,
                judged.After, cancellationToken)
            : judged.After;

        var rows = await workloadInstanceRepository.ListByPluginInstanceAsync(instance.Id, cancellationToken);
        var pins = consented is null
            ? new Dictionary<string, Reeve.Workloads.Abstractions.Domain.Network.WorkloadAttachmentPin>(StringComparer.Ordinal)
            : await attachmentPins.PinsAsync(
                Reeve.Infrastructure.Workloads.Consent.WorkloadConsentEnforcer.ConsentedOperatorNetworkNames(judged.After, consented)
                    .Where(entry => rows.Any(row => string.Equals(row.WorkloadId, entry.Key, StringComparison.Ordinal)))
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal),
                cancellationToken);

        return new JudgedWorkloadUpdate(
            new Reeve.Workloads.Abstractions.WorkloadWritePrecondition
            {
                RequirementsFingerprint = judged.Fingerprint,
                AttachmentPins = pins,
            },
            joinedRequired);
    }

    private async Task<bool> ParkedForApprovalAsync(
        Guid? actorUserId, string repositorySlug, string version, string pluginTypeId, Guid instanceId,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment,
        CancellationToken cancellationToken)
    {
        var review = updateReview is null
            ? null
            : await updateReview.ReviewTypeAsync(pluginTypeId, instanceId, version, deployment, cancellationToken);
        if (review is { MayApplyUnattended: true })
        {
            return false;
        }

        var reasons = review?.Permit?.ParkReasons ?? [];
        var parked = autoUpdatePark is null
            ? Reeve.Infrastructure.Workloads.Update.WorkloadAutoUpdateParkOutcome.NoSubscription
            : await autoUpdatePark.ParkAsync(pluginTypeId, version, reasons, cancellationToken);
        if (parked == Reeve.Infrastructure.Workloads.Update.WorkloadAutoUpdateParkOutcome.AlreadyParked)
        {
            return true;
        }

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.update.workload_intent_started", PluginRepositoryService.PluginInstanceEntityType, instanceId, new
            {
                Slug = repositorySlug,
                Version = version,
                PluginTypeId = pluginTypeId,
                isAutoUpdate = true,
                outcome = "Parked",
                park = parked.ToString(),
                reasons = reasons.Select(reason => reason.Kind.ToString()),
            }),
            cancellationToken);

        LogAutoUpdateParkedForApproval(logger, pluginTypeId, version, parked, reasons.Count, review?.Permit is not null);
        return true;
    }

    internal async Task<bool> ParkedBeforeStagingAsync(
        PluginAutoUpdateSubscription sub, PluginRepositoryRelease release, CancellationToken cancellationToken)
    {
        using var autoUpdateAudit = Reeve.Infrastructure.Auditing.AutoUpdateAuditScope.Enter();
        if (PluginReleaseManifest.ParseManifest(release.ManifestJson, logger).Deployment is not { } deployment)
        {
            return false;
        }

        var instanceIds = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.PluginTypeId == sub.PluginTypeId)
            .OrderBy(instance => instance.CreatedAtUtc).ThenBy(instance => instance.Id)
            .Select(instance => instance.Id)
            .ToListAsync(cancellationToken);
        foreach (var instanceId in instanceIds)
        {
            if ((await workloadInstanceRepository.ListByPluginInstanceAsync(instanceId, cancellationToken)).Count > 0)
            {
                var repo = await db.PluginRepositories.AsNoTracking()
                    .FirstAsync(repository => repository.Id == sub.RepositoryId, cancellationToken);
                return await ParkedForApprovalAsync(
                    await SystemAdminUserResolver.ResolveAsync(db, cancellationToken), repo.Slug, release.Version,
                    sub.PluginTypeId, instanceId, deployment, cancellationToken);
            }
        }

        return false;
    }

    private async Task<IReadOnlyDictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements>> ReadTypeRequirementsAsync(
        string pluginTypeId, Guid targetId, string version,
        IReadOnlyDictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements> target,
        CancellationToken cancellationToken)
    {
        var ids = await db.PluginInstances.AsNoTracking().Where(i => i.PluginTypeId == pluginTypeId)
            .OrderBy(i => i.CreatedAtUtc).ThenBy(i => i.Id).Select(i => i.Id).ToListAsync(cancellationToken);
        return await TypeWorkloadRequirementsJoin.ReadAsync(ids, targetId, pluginTypeId, version, target,
            workloadInstanceRepository, workloadRequirements!, logger, cancellationToken);
    }

    internal async Task RefuseDeletedInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (!await db.PluginInstances.AsNoTracking().AnyAsync(instance => instance.Id == instanceId, cancellationToken))
        {
            throw new PluginInstallFailedException(
                PluginRepositoryService.InstanceDeletedReason,
                $"Plugin instance '{instanceId}' was deleted while its update was being prepared. No update was started.");
        }
    }

    internal async Task EnsurePreparedWorkloadMembersUnchangedAsync(
        string pluginTypeId,
        IReadOnlyCollection<Guid> preparedMemberIds,
        CancellationToken cancellationToken)
    {
        var typeInstances = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.PluginTypeId == pluginTypeId && instance.DeletingSinceUtc == null)
            .ToListAsync(cancellationToken);
        var currentMembers = new HashSet<Guid>();
        foreach (var instance in typeInstances)
        {
            if ((await workloadInstanceRepository.ListByPluginInstanceAsync(instance.Id, cancellationToken)).Count > 0)
            {
                currentMembers.Add(instance.Id);
            }
        }

        if (!currentMembers.SetEquals(preparedMemberIds))
        {
            throw new PluginInstallFailedException(
                PluginRepositoryService.InstallInProgressReason,
                "The plugin's workload instances changed while its update was being prepared. Nothing was started; retry the update.");
        }
    }

    internal static PluginInstallFailedException? RefusalFor(UpdateStagingAnswer answer, string pluginTypeId, string version)
        => answer switch
        {
            UpdateStagingAnswer.InstalledButParametersNotApplied => new PluginInstallFailedException(
                PluginRepositoryService.InstallInProgressReason,
                $"'{pluginTypeId}' just finished updating to {version}, so the submitted deployment parameters were not applied. Submit them again."),
            _ => null,
        };

    internal static bool ParametersAreStored(
        IReadOnlyDictionary<string, string?> submitted,
        IEnumerable<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance> rows,
        Reeve.Workloads.Core.WorkloadParameterSecretCodec codec)
        => WorkloadSecretBindingPolicy.MatchesStored(submitted,
            rows.Select(row => row.GetResolvedParameters()), codec);

    internal Task<Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationResult> InitiateWorkloadUpdateAsync(
        Guid actorUserId,
        string version,
        Guid pluginInstanceId,
        Guid intentId,
        JudgedWorkloadUpdate judged,
        IReadOnlyDictionary<string, string?>? operatorParameters,
        IReadOnlyList<string>? adoptedResourceWorkloadIds,
        CancellationToken cancellationToken)
        => workloadUpdateInitiator.InitiateAsync(
            new Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationRequest
            {
                PluginInstanceId = pluginInstanceId,
                CandidateVersion = version,
                Precondition = judged.Precondition,
                ActorUserId = actorUserId,
                OperatorParameters = operatorParameters,
                AdoptDeclaredResourceWorkloadIds = adoptedResourceWorkloadIds,
                IntentId = intentId,
            },
            cancellationToken);

    internal async Task<Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationResult> InitiateWorkloadUpdateCohortAsync(
        Guid actorUserId,
        string version,
        IReadOnlyList<PluginUpdateMember> members,
        IReadOnlyList<Guid> intentIds,
        CancellationToken cancellationToken)
    {
        var cohortInitiator = workloadUpdateInitiator as Reeve.Workloads.Abstractions.Update.IWorkloadUpdateCohortInitiator
            ?? throw new PluginInstallFailedException(
                PluginRepositoryService.InstallInProgressReason,
                "This host cannot start an update cohort yet. Retry after every host replica has been upgraded.");

        var result = await cohortInitiator.InitiateCohortAsync(
            new Reeve.Workloads.Abstractions.Update.WorkloadUpdateCohortInitiationRequest
            {
                CandidateVersion = version,
                ActorUserId = actorUserId,
                Members = members.Select((member, index) => new Reeve.Workloads.Abstractions.Update.WorkloadUpdateCohortMember
                {
                    GroupInstanceId = member.Instance.Id,
                    Precondition = member.Judged.Precondition,
                    OperatorParameters = member.Parameters,
                    AdoptDeclaredResourceWorkloadIds = member.Adoptions,
                    IntentId = intentIds[index],
                }).ToArray(),
            },
            cancellationToken);

        return new Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationResult
        {
            Outcome = result.Outcome,
            RefusalMessage = result.RefusalMessage,
            SubmittedParametersDiffer = result.SubmittedParametersDiffer,
            PointOfNoReturn = result.PointOfNoReturn,
        };
    }

    internal async Task<UpdateStagingAnswer?> LandedAnswerAsync(
        Guid repositoryId, string pluginTypeId, string version, Guid clickedInstanceId, IReadOnlyList<Guid> memberInstanceIds,
        IReadOnlyDictionary<string, string?>? operatorParameters, IReadOnlyList<string>? adoptedResourceWorkloadIds,
        CancellationToken cancellationToken)
    {
        var installation = await db.FindInstallationAsync(pluginTypeId, cancellationToken);
        var landedFromThisRepository = installation is not null
            && installation.RepositoryId == repositoryId
            && string.Equals(installation.InstalledVersion, version, StringComparison.Ordinal);
        if (!landedFromThisRepository || await AnyMemberUpdatingAsync(memberInstanceIds, cancellationToken))
            return null;

        var nothingToApply = adoptedResourceWorkloadIds is not { Count: > 0 }
            && (operatorParameters is not { Count: > 0 }
                || ParametersAreStored(
                    operatorParameters,
                    await workloadInstanceRepository.ListByPluginInstanceAsync(clickedInstanceId, cancellationToken), workloadParameterSecretCodec));
        return nothingToApply
            ? UpdateStagingAnswer.AlreadyInstalled
            : UpdateStagingAnswer.InstalledButParametersNotApplied;
    }

    private async Task<bool> AnyMemberUpdatingAsync(IReadOnlyList<Guid> memberInstanceIds, CancellationToken cancellationToken)
    {
        foreach (var memberInstanceId in memberInstanceIds)
        {
            if (await activeUpdates.ForInstanceAsync(memberInstanceId, cancellationToken) is not null)
                return true;
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Auto-update of {PluginTypeId} to {Version} parked for approval ({Park}, {ReasonCount} reason(s), review built: {Reviewed}).")]
    private static partial void LogAutoUpdateParkedForApproval(ILogger logger, string pluginTypeId, string version, Reeve.Infrastructure.Workloads.Update.WorkloadAutoUpdateParkOutcome park, int reasonCount, bool reviewed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deployment-bearing update of {PluginTypeId} to {Version} routed through the update orchestrator (instance {InstanceId}, auto={Auto}) — outcome {Outcome}, intent {IntentId}. InstalledVersion NOT bumped here; the orchestrator commits it at SwappingModule.")]
    internal static partial void LogDeploymentUpdateRouted(ILogger logger, string pluginTypeId, string version, Guid instanceId, bool auto, Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome outcome, Guid? intentId);
}
