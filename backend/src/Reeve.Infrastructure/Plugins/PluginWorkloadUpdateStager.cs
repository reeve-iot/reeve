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
    Initiated,
    AlreadyInstalled,
    InstalledButParametersNotApplied,
    RunningUpdateTargetsOtherVersion,
}

internal sealed record UpdateStaging(
    UpdateStagingAnswer Answer,
    Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationResult? Initiation = null,
    string? RunningTarget = null);

internal sealed partial class PluginWorkloadUpdateStager(
    ReeveDbContext db,
    Reeve.Infrastructure.Workloads.Consent.IDeploymentConsentStore consentStore,
    IAuditWriter auditWriter,
    ISystemClock clock,
    Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator workloadUpdateInitiator,
    Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
    Reeve.Workloads.Core.WorkloadParameterSecretCodec workloadParameterSecretCodec,
    ILogger<PluginRepositoryService> logger,
    Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder attachmentPins,
    IHostBuildConsensus hostBuilds,
    IActivePluginUpdates activeUpdates,
    Reeve.Workloads.Abstractions.IWorkloadRequirementsService? workloadRequirements,
    Reeve.Infrastructure.Workloads.Update.IWorkloadUpdateReviewService? updateReview,
    Reeve.Infrastructure.Workloads.Update.IWorkloadAutoUpdateParkStore? autoUpdatePark,
    PluginInstallLocks locks)
{
    internal async Task<JudgedWorkloadUpdate?> JudgeWorkloadUpdateAsync(
        Guid actorUserId,
        PluginRepository repo,
        PluginRepositoryRelease release,
        ManifestDocument manifest,
        PluginInstance instance,
        PluginGrant grantForConsent,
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
        var consented = await consentStore.GetProfileAsync(
            grantForConsent.RepositoryId, grantForConsent.PluginTypeId, cancellationToken);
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

        var typeKey = sub.PluginTypeId.Trim().ToLowerInvariant();
        var instanceIds = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.PluginTypeId.Trim().ToLower() == typeKey)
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
        var typeKey = pluginTypeId.Trim().ToLowerInvariant();
        var ids = await db.PluginInstances.AsNoTracking().Where(i => i.PluginTypeId.Trim().ToLower() == typeKey)
            .OrderBy(i => i.CreatedAtUtc).ThenBy(i => i.Id).Select(i => i.Id).ToListAsync(cancellationToken);
        return await TypeWorkloadRequirementsJoin.ReadAsync(ids, targetId, pluginTypeId, version, target,
            workloadInstanceRepository, workloadRequirements!, logger, cancellationToken);
    }

    internal async Task RecordUpdateConsentAsync(
        PluginGrant grantForConsent,
        IReadOnlyDictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements> required,
        IReadOnlyDictionary<string, IReadOnlyList<string>> attachmentNames,
        bool onlyMissing,
        CancellationToken cancellationToken)
    {
        if (!Reeve.Domain.Entities.DeploymentGrantPrecedence.PermitsDeployment(grantForConsent))
        {
            return;
        }

        try
        {
            var toRecord = required;
            if (onlyMissing)
            {
                var recorded = (await consentStore.GetProfileAsync(
                    grantForConsent.RepositoryId, grantForConsent.PluginTypeId, cancellationToken))?.Workloads;
                toRecord = required
                    .Where(entry => recorded?.ContainsKey(entry.Key) != true)
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            }

            if (toRecord.Count == 0)
            {
                return;
            }

            var priorConsent = Reeve.Infrastructure.Workloads.Consent.ConsentColumnJson.SerializeProfileOrEmpty(
                await consentStore.GetProfileAsync(grantForConsent.RepositoryId, grantForConsent.PluginTypeId, cancellationToken));
            await consentStore.WidenProfileAsync(
                grantForConsent.RepositoryId, grantForConsent.PluginTypeId, toRecord, clock.UtcNow, cancellationToken);
            var staged = WorkloadDeploymentConsent.StagedAttachmentNames(toRecord, attachmentNames);
            await consentStore.RecordAttachmentNamesAsync(
                grantForConsent.RepositoryId, grantForConsent.PluginTypeId, staged, clock.UtcNow, cancellationToken);
            var stagedConsent = Reeve.Infrastructure.Workloads.Consent.ConsentColumnJson.SerializeProfileOrEmpty(
                await consentStore.GetProfileAsync(grantForConsent.RepositoryId, grantForConsent.PluginTypeId, cancellationToken));
            if (!string.Equals(priorConsent, stagedConsent, StringComparison.Ordinal))
                (db.PluginGrants.Local.FirstOrDefault(grant => grant.Id == grantForConsent.Id) ?? grantForConsent)
                    .NoteUpdateConsent(priorConsent, stagedConsent);

            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Recording consent for the staged update of plugin type '{PluginTypeId}' failed; the consent enforcer holds what it does not cover.",
                grantForConsent.PluginTypeId);
        }
    }

    private async Task EnsurePreparedWorkloadMembersUnchangedAsync(
        string pluginTypeId,
        IReadOnlyCollection<Guid> preparedMemberIds,
        CancellationToken cancellationToken)
    {
        var normalizedTypeId = PluginInstallLocks.NormalizePluginTypeId(pluginTypeId);
        var typeInstances = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.PluginTypeId.Trim().ToLower() == normalizedTypeId && instance.DeletingSinceUtc == null)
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

    internal static PluginInstallFailedException? RefusalFor(UpdateStaging staging, string pluginTypeId, string version)
        => staging.Answer switch
        {
            UpdateStagingAnswer.RunningUpdateTargetsOtherVersion => new PluginInstallFailedException(
                PluginRepositoryService.InstallInProgressReason,
                $"An update of '{pluginTypeId}' to {staging.RunningTarget} is running, so {version} was not staged. Try again once it finishes; if its roll is halted, the roll has to be retried or given up first, and the update has to end after that."),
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

    internal async Task<UpdateStaging> InitiateWorkloadUpdateAsync(
        Guid actorUserId,
        Guid repositoryId,
        string pluginTypeId,
        string version,
        Guid pluginInstanceId,
        JudgedWorkloadUpdate judged,
        IReadOnlyDictionary<string, string?>? operatorParameters,
        IReadOnlyList<string>? adoptedResourceWorkloadIds,
        bool isAutoUpdate,
        IReadOnlyCollection<Guid> preparedWorkloadMemberIds,
        CancellationToken cancellationToken)
    {
        await using var updateStart = await locks.HoldUpdateStartAsync(pluginTypeId, pluginInstanceId, isAutoUpdate, cancellationToken);
        await EnsurePreparedWorkloadMembersUnchangedAsync(pluginTypeId, preparedWorkloadMemberIds, cancellationToken);
        PluginOperationAbandonedException.ThrowIfLost("starting the update", updateStart.Lost);

        var installation = Reeve.Domain.Entities.PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken), pluginTypeId);
        var landedFromThisRepository = installation is not null
            && installation.RepositoryId == repositoryId
            && string.Equals(installation.InstalledVersion, version, StringComparison.Ordinal);
        if (landedFromThisRepository
            && await activeUpdates.ForInstanceAsync(pluginInstanceId, cancellationToken) is null)
        {
            var nothingToApply = adoptedResourceWorkloadIds is not { Count: > 0 }
                && (operatorParameters is not { Count: > 0 }
                    || ParametersAreStored(
                        operatorParameters, await workloadInstanceRepository.ListByPluginInstanceAsync(pluginInstanceId, cancellationToken), workloadParameterSecretCodec));
            return new UpdateStaging(nothingToApply
                ? UpdateStagingAnswer.AlreadyInstalled
                : UpdateStagingAnswer.InstalledButParametersNotApplied);
        }

        var initiation = await workloadUpdateInitiator.InitiateAsync(
            new Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationRequest
            {
                PluginInstanceId = pluginInstanceId,
                CandidateVersion = version,
                Precondition = judged.Precondition,
                ActorUserId = actorUserId,
                OperatorParameters = operatorParameters,
                AdoptDeclaredResourceWorkloadIds = adoptedResourceWorkloadIds,
            },
            cancellationToken);

        if (initiation.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.AlreadyInProgress
            && initiation.IntentId is { } runningId
            && await activeUpdates.TargetVersionAsync(runningId, cancellationToken) is { Length: > 0 } runningTarget
            && !string.Equals(runningTarget, version, StringComparison.Ordinal))
        {
            return new UpdateStaging(UpdateStagingAnswer.RunningUpdateTargetsOtherVersion, initiation, runningTarget);
        }

        return new UpdateStaging(UpdateStagingAnswer.Initiated, initiation);
    }

    internal async Task<UpdateStaging> InitiateWorkloadUpdateCohortAsync(
        Guid actorUserId,
        PluginRepository repo,
        PluginRepositoryRelease release,
        Guid repositoryId,
        string pluginTypeId,
        string version,
        Guid clickedInstanceId,
        IReadOnlyList<(PluginInstance Instance, JudgedWorkloadUpdate Judged,
            IReadOnlyDictionary<string, string?>? Parameters, IReadOnlyList<string>? Adoptions)> members,
        IReadOnlyDictionary<string, string?>? operatorParameters,
        IReadOnlyList<string>? adoptedResourceWorkloadIds,
        PluginGrant grantForConsent,
        IReadOnlyDictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements> required,
        IReadOnlyDictionary<string, IReadOnlyList<string>> attachmentNames,
        bool isAutoUpdate,
        CancellationToken cancellationToken)
    {
        await using var updateStart = await locks.HoldUpdateStartAsync(pluginTypeId, clickedInstanceId, isAutoUpdate, cancellationToken);
        await EnsurePreparedWorkloadMembersUnchangedAsync(
            pluginTypeId, members.Select(member => member.Instance.Id).ToArray(), cancellationToken);

        await RefuseSplitHostBuildsAsync(actorUserId, repo, release, pluginTypeId, cancellationToken);

        if (await LandedCohortAnswerAsync(
                repositoryId, pluginTypeId, version, clickedInstanceId, members.Select(member => member.Instance.Id).ToArray(),
                operatorParameters, adoptedResourceWorkloadIds, cancellationToken) is { } landed)
            return landed;

        PluginOperationAbandonedException.ThrowIfLost("starting the update cohort", updateStart.Lost);

        var cohortInitiator = workloadUpdateInitiator as Reeve.Workloads.Abstractions.Update.IWorkloadUpdateCohortInitiator
            ?? throw new PluginInstallFailedException(
                PluginRepositoryService.InstallInProgressReason,
                "This host cannot start an update cohort yet. Retry after every host replica has been upgraded.");

        var result = await cohortInitiator.InitiateCohortAsync(
            new Reeve.Workloads.Abstractions.Update.WorkloadUpdateCohortInitiationRequest
            {
                CandidateVersion = version,
                ActorUserId = actorUserId,
                Members = members.Select(member => new Reeve.Workloads.Abstractions.Update.WorkloadUpdateCohortMember
                {
                    GroupInstanceId = member.Instance.Id,
                    Precondition = member.Judged.Precondition,
                    OperatorParameters = member.Parameters,
                    AdoptDeclaredResourceWorkloadIds = member.Adoptions,
                }).ToArray(),
            },
            cancellationToken);

        var clickedIntentId = result.Members.FirstOrDefault(member => member.GroupInstanceId == clickedInstanceId)?.IntentId;
        var initiation = ClickedInitiation(result, clickedIntentId);

        if (initiation.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.Started)
        {
            await RecordUpdateConsentAsync(grantForConsent, required, attachmentNames, onlyMissing: isAutoUpdate, cancellationToken);
        }

        if (initiation.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.AlreadyInProgress
            && clickedIntentId is { } runningId
            && await activeUpdates.TargetVersionAsync(runningId, cancellationToken) is { Length: > 0 } runningTarget
            && !string.Equals(runningTarget, version, StringComparison.Ordinal))
        {
            return new UpdateStaging(UpdateStagingAnswer.RunningUpdateTargetsOtherVersion, initiation, runningTarget);
        }

        return new UpdateStaging(UpdateStagingAnswer.Initiated, initiation);
    }

    private async Task RefuseSplitHostBuildsAsync(
        Guid actorUserId, PluginRepository repo, PluginRepositoryRelease release, string pluginTypeId, CancellationToken cancellationToken)
    {
        if (await hostBuilds.FindSplitAsync(cancellationToken) is not { } split)
            return;

        var reason = split.IsMissingSelf
            ? PluginInstallFailedException.HostMembershipUnconfirmedReason
            : PluginInstallFailedException.HostBuildsMixedReason;
        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                new { repo.Slug, release.Version, manifestPluginTypeId = pluginTypeId, reason }),
            cancellationToken);
        throw new PluginInstallFailedException(
            reason,
            $"{split.Description} A workload update cohort is not started until every replica runs this host build; retry then.");
    }

    private async Task<UpdateStaging?> LandedCohortAnswerAsync(
        Guid repositoryId, string pluginTypeId, string version, Guid clickedInstanceId, IReadOnlyList<Guid> memberInstanceIds,
        IReadOnlyDictionary<string, string?>? operatorParameters, IReadOnlyList<string>? adoptedResourceWorkloadIds,
        CancellationToken cancellationToken)
    {
        var installation = Reeve.Domain.Entities.PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken), pluginTypeId);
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
        return new UpdateStaging(nothingToApply
            ? UpdateStagingAnswer.AlreadyInstalled
            : UpdateStagingAnswer.InstalledButParametersNotApplied);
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

    private static Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationResult ClickedInitiation(
        Reeve.Workloads.Abstractions.Update.WorkloadUpdateCohortInitiationResult result, Guid? clickedIntentId)
    {
        if (result.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.Started
            && clickedIntentId is null)
        {
            return Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationResult.Refused(
                "The update cohort did not return an intent for the requested instance.");
        }

        if (result.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.AlreadyInProgress
            && clickedIntentId is null)
        {
            throw new PluginInstallFailedException(
                PluginRepositoryService.UpdateAlreadyInProgressReason,
                "An update of this plugin is already running, but it does not include the requested instance. Wait for it to "
                + "finish before retrying; if its roll is halted, the roll has to be retried or given up first, and the update has to end after that.");
        }

        return new Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationResult
        {
            Outcome = result.Outcome,
            IntentId = clickedIntentId,
            RefusalMessage = result.RefusalMessage,
            SubmittedParametersDiffer = result.SubmittedParametersDiffer,
            PointOfNoReturn = result.PointOfNoReturn,
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Auto-update of {PluginTypeId} to {Version} parked for approval ({Park}, {ReasonCount} reason(s), review built: {Reviewed}).")]
    private static partial void LogAutoUpdateParkedForApproval(ILogger logger, string pluginTypeId, string version, Reeve.Infrastructure.Workloads.Update.WorkloadAutoUpdateParkOutcome park, int reasonCount, bool reviewed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deployment-bearing update of {PluginTypeId} to {Version} routed through the update orchestrator (instance {InstanceId}, auto={Auto}) — outcome {Outcome}, intent {IntentId}. InstalledVersion NOT bumped here; the orchestrator commits it at SwappingModule.")]
    internal static partial void LogDeploymentUpdateRouted(ILogger logger, string pluginTypeId, string version, Guid instanceId, bool auto, Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome outcome, Guid? intentId);
}
