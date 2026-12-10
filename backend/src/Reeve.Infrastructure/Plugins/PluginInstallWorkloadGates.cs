using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Secrets;
using Reeve.Workloads.Domain;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstallWorkloadGates(
    ReeveDbContext db,
    Reeve.Infrastructure.Workloads.Consent.IDeploymentConsentStore consentStore,
    IAuditWriter auditWriter,
    Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
    ILogger<PluginRepositoryService> logger,
    Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator networkAttachmentEvaluator,
    Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService networkAttachmentEnumeration,
    Reeve.Workloads.Abstractions.Providers.IWorkloadProviderRegistry providerRegistry,
    IHostBuildConsensus hostBuilds,
    IPluginRollFleetGate rollFleet,
    Reeve.Workloads.Abstractions.IWorkloadOrchestratorSettingsService? workloadOrchestratorSettings)
{
    internal async Task EnforceDeploymentFeasibilityGateAsync(
        Guid actorUserId,
        PluginRepository repo,
        PluginRepositoryRelease release,
        ManifestDocument manifest,
        bool isAutoUpdate,
        CancellationToken cancellationToken)
    {
        if (isAutoUpdate || manifest.Deployment is null)
        {
            return;
        }

        var installation = Reeve.Domain.Entities.PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken),
            manifest.PluginTypeId);
        var installedVersion = installation?.InstalledVersion;

        if (installation is null
            || string.Equals(installedVersion, release.Version, StringComparison.Ordinal))
        {
            return;
        }

        var previousDeployment = await WorkloadDeploymentConsent.LoadInstalledDeploymentAsync(
            installation, new Reeve.Infrastructure.Workloads.EfPluginReleaseManifests(db), logger, cancellationToken);
        var refusal = WorkloadDeploymentConsent.EvaluateDeploymentFeasibilityRefusal(
            previousDeployment, manifest.Deployment, installedVersion, release.Version);
        if (refusal is null)
        {
            return;
        }

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                new
                {
                    repo.Slug,
                    release.Version,
                    manifest.PluginTypeId,
                    reason = PluginRepositoryService.DeploymentInfeasibleReason,
                    installedVersion,
                }),
            cancellationToken);

        logger.LogWarning(
            "Refusing the update of '{PluginTypeId}' {From} → {To} before any side-effect: {Refusal}",
            manifest.PluginTypeId, installedVersion, release.Version, refusal);

        throw new PluginInstallFailedException(PluginRepositoryService.DeploymentInfeasibleReason, refusal);
    }

    internal async Task EnforceUniformHostBuildGateAsync(
        Guid actorUserId,
        PluginRepository repo,
        PluginRepositoryRelease release,
        ManifestDocument manifest,
        CancellationToken cancellationToken)
    {
        if (manifest.Deployment is null)
        {
            return;
        }

        var installation = Reeve.Domain.Entities.PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken),
            manifest.PluginTypeId);
        if (installation is null
            || string.Equals(installation.InstalledVersion, release.Version, StringComparison.Ordinal))
        {
            return;
        }

        if (rollFleet.TryRefuse(out var unset))
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, manifest.PluginTypeId, reason = PluginInstallFailedException.FleetSizeUnsetReason }),
                cancellationToken);
            throw new PluginInstallFailedException(PluginInstallFailedException.FleetSizeUnsetReason, unset);
        }

        if (await hostBuilds.FindSplitAsync(cancellationToken) is not { } split)
        {
            return;
        }

        var refusalReason = split.IsMissingSelf
            ? PluginInstallFailedException.HostMembershipUnconfirmedReason
            : PluginInstallFailedException.HostBuildsMixedReason;
        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                new { repo.Slug, release.Version, manifest.PluginTypeId, reason = refusalReason }),
            cancellationToken);

        var nextStep = split.IsMissingSelf
            ? "Retry after this replica appears in live membership."
            : "An update is not started until the host rollout finishes; try again then.";
        throw new PluginInstallFailedException(
            refusalReason,
            $"{split.Description} {nextStep} Nothing was changed.");
    }

    internal async Task<Reeve.Workloads.Abstractions.Contracts.WorkloadProviderId> ResolveConsentProviderAsync(
        string pluginTypeId, CancellationToken cancellationToken)
    {
        var typeKey = pluginTypeId.Trim().ToLowerInvariant();
        var instanceIds = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.PluginTypeId.Trim().ToLower() == typeKey)
            .OrderBy(instance => instance.CreatedAtUtc).ThenBy(instance => instance.Id)
            .Select(instance => instance.Id)
            .ToListAsync(cancellationToken);
        foreach (var instanceId in instanceIds)
        {
            if (Reeve.Infrastructure.Workloads.WorkloadBoundProvider.Of(
                    await workloadInstanceRepository.ListByPluginInstanceAsync(instanceId, cancellationToken)) is { } bound)
            {
                return bound;
            }
        }

        return await ResolveConfiguredWorkloadProviderAsync(cancellationToken);
    }

    private async Task<Reeve.Workloads.Abstractions.Contracts.WorkloadProviderId> ResolveConfiguredWorkloadProviderAsync(CancellationToken cancellationToken)
    {
        if (workloadOrchestratorSettings is null)
        {
            return Reeve.Workloads.Providers.Kubernetes.KubernetesProvider.Id;
        }

        try
        {
            var settings = await workloadOrchestratorSettings.GetAsync(cancellationToken).ConfigureAwait(false);
            return settings.EffectiveProvider;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex,
                "Consent-profile derivation: workload-orchestrator settings read failed; defaulting the provider to Kubernetes (the ⊆-gated security axis is provider-independent).");
            return Reeve.Workloads.Providers.Kubernetes.KubernetesProvider.Id;
        }
    }

    internal Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor DescribeProvider(
        Reeve.Workloads.Abstractions.Contracts.WorkloadProviderId provider)
        => providerRegistry.Describe(provider);

    internal async Task EnforceNetworkAttachmentGateAsync(
        Guid actorUserId,
        PluginRepository repo,
        PluginRepositoryRelease release,
        string pluginTypeId,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment,
        InstallPluginFromRepositoryRequest request,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> effectiveParameters,
        bool isAutoUpdate,
        CancellationToken cancellationToken)
    {
        if (isAutoUpdate || deployment is null)
        {
            return;
        }

        var candidates = deployment.Workloads
            .Where(w => w.Network is { } n && n.Attachments.Count > 0)
            .ToList();
        if (candidates.Count == 0)
        {
            return;
        }

        var provider = await ResolveConsentProviderAsync(pluginTypeId, cancellationToken);
        var operatorValues = request.DeploymentParameters ?? WorkloadDeploymentParameters.EmptyDeploymentParameters;

        Reeve.Workloads.Abstractions.Contracts.WorkloadNetworkAttachmentListResponse? enumeration = null;

        foreach (var workload in candidates)
        {
            IReadOnlyDictionary<string, string?> resolved;
            try
            {
                resolved = Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.Resolve(
                    workload, effectiveParameters.GetValueOrDefault(workload.Id) ?? operatorValues, DescribeProvider(provider));
            }
            catch (Exception ex)
            {
                throw await NetworkAttachmentRefusalAsync(
                    actorUserId, repo, release, workload.Id, [], checkId: null,
                    $"Reeve could not resolve the network parameters of workload '{workload.Id}', so it cannot "
                        + $"verify what network this install would attach to: {ex.Message}",
                    cancellationToken);
            }

            var resolvedForProfile = resolved
                .Where(kvp => kvp.Value is not null)
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value!, StringComparer.Ordinal);

            var mode = Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements
                .FromWorkload(workload, resolvedForProfile)
                .NetworkMode;

            if (mode != Reeve.Workloads.Abstractions.Contracts.WorkloadNetworkMode.OperatorNetwork)
            {
                continue;
            }

            var names = Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.SplitNames(
                resolved.GetValueOrDefault(
                    Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter));

            enumeration ??= await networkAttachmentEnumeration.ListAsync(cancellationToken);

            var byName = enumeration.Items
                .GroupBy(i => i.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            var evaluation = await networkAttachmentEvaluator.EvaluateAsync(
                new Reeve.Workloads.Abstractions.Network.NetworkAttachmentEvaluationRequest
                {
                    Provider = enumeration.Provider,
                    Mode = mode,
                    Kind = workload.Kind,
                    Attachments = names.Select(name => WorkloadDeploymentConsent.ToAttachmentObservation(name, byName)).ToList(),
                    EnumerationUnavailableReason = enumeration.UnavailableReason,
                    NodeEligibilitySelector = ResolvedNodeEligibilitySelector(workload, resolved),
                },
                cancellationToken);

            if (evaluation.HasBlockingError)
            {
                var offending = FirstBlockingCheck(evaluation)!;
                throw await NetworkAttachmentRefusalAsync(
                    actorUserId, repo, release, workload.Id, names, offending.Id, offending.Message,
                    cancellationToken);
            }
        }
    }

    private static Dictionary<string, string>? ResolvedNodeEligibilitySelector(
        Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest workload,
        IReadOnlyDictionary<string, string?> resolved)
    {
        var present = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in workload.Parameters)
        {
            if (parameter.Type != Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadParameterType.NodeSelector
                || string.IsNullOrEmpty(parameter.Name))
            {
                continue;
            }

            if (resolved.TryGetValue(parameter.Name, out var raw) && !string.IsNullOrWhiteSpace(raw))
            {
                present[parameter.Name] = raw.Trim();
            }
        }

        return present.Count == 0 ? null : present;
    }

    private static Reeve.Workloads.Abstractions.Providers.PreflightCheck? FirstBlockingCheck(
        Reeve.Workloads.Abstractions.Network.NetworkAttachmentEvaluation evaluation)
        => evaluation.Checks.FirstOrDefault(c =>
            !c.Passed
            && c.Severity == Reeve.Workloads.Abstractions.Providers.PreflightSeverity.Error);

    private async Task<PluginInstallFailedException> NetworkAttachmentRefusalAsync(
        Guid actorUserId,
        PluginRepository repo,
        PluginRepositoryRelease release,
        string workloadId,
        IReadOnlyList<string> attachments,
        string? checkId,
        string message,
        CancellationToken cancellationToken)
    {
        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                new
                {
                    repo.Slug,
                    release.Version,
                    reason = PluginRepositoryService.NetworkAttachmentRefusedReason,
                    workloadId,
                    attachments,
                    checkId,
                }),
            cancellationToken);

        return new PluginInstallFailedException(PluginRepositoryService.NetworkAttachmentRefusedReason, message);
    }

    internal async Task<IReadOnlyDictionary<string, string?>> ReseedOmittedReservedParametersAsync(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        PluginInstance? targetInstance,
        IReadOnlyDictionary<string, string?> submitted,
        IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance>? knownRows,
        CancellationToken cancellationToken)
    {
        const string userNamespaceKey =
            Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.UserNamespaceParameterName;
        var networkNeedsStored =
            !(submitted.ContainsKey(Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.NetworkModeParameter)
                && submitted.ContainsKey(Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter))
            && deployment.Workloads.Any(WorkloadDeploymentParameters.ReservesTheReservedNetworkParameters);
        if (!networkNeedsStored
            && submitted.ContainsKey(userNamespaceKey)
            && submitted.ContainsKey(Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.AppArmorProfileParameterName))
            return submitted;
        if (targetInstance is null)
            return submitted;

        var rows = knownRows;
        if (rows is null)
            rows = await workloadInstanceRepository.ListByPluginInstanceAsync(targetInstance.Id, cancellationToken).ConfigureAwait(false);
        var stored = rows.Select(row => (row.WorkloadId, row.GetResolvedParameters())).ToList();
        var reseeded = networkNeedsStored
            ? WorkloadDeploymentParameters.ReseedOmittedReservedNetworkParameters(deployment, stored, submitted, logger)
            : submitted;
        var declaredWorkloadIds = deployment.Workloads.Select(workload => workload.Id).ToHashSet(StringComparer.Ordinal);
        var currentStored = stored.Where(row => declaredWorkloadIds.Contains(row.WorkloadId)).ToList();
        return WorkloadDeploymentParameters.ReseedOmittedAppArmorProfileParameter(
            currentStored, WorkloadDeploymentParameters.ReseedOmittedUserNamespaceParameter(currentStored, reseeded, logger), logger);
    }

    internal async Task<bool> IsConsentCoveredByPriorInstallAsync(
        Guid repositoryId,
        ManifestDocument manifest,
        Reeve.Domain.Workloads.ConsentedDeploymentProfile? candidate,
        CancellationToken cancellationToken)
    {
        if (candidate is null)
        {
            return false;
        }

        var recordedGrant = Reeve.Domain.Entities.DeploymentGrantPrecedence.ForSourceForConsent(
            await db.PluginGrants.AsNoTracking()
                .Where(g => g.RepositoryId == repositoryId).ToListAsync(cancellationToken),
            repositoryId, manifest.PluginTypeId);

        if (recordedGrant is null)
        {
            return false;
        }

        var recordedProfile = await consentStore.GetProfileAsync(
            recordedGrant.RepositoryId, recordedGrant.PluginTypeId, cancellationToken);
        return WorkloadDeploymentConsent.ConsentCoveredByPriorInstall(recordedProfile, candidate);
    }

    internal async Task AuditWorkloadBindingChangesAsync(Guid actorUserId, Guid pluginInstanceId,
        IReadOnlyList<WorkloadSecretBindingPolicy.WorkloadChange> changes, CancellationToken cancellationToken)
    {
        foreach (var change in changes)
        {
            if (change.Change.PreviousReference is { } previous)
            {
                await auditWriter.WriteAsync(new AuditEntry(actorUserId, "secrets.unbind", PluginRepositoryService.PluginInstanceEntityType, pluginInstanceId,
                    new { workload = change.WorkloadId, field = change.Change.Field, reference = previous }), cancellationToken).ConfigureAwait(false);
            }
            if (change.Change.CurrentReference is { } current)
            {
                await auditWriter.WriteAsync(new AuditEntry(actorUserId, "secrets.bind", PluginRepositoryService.PluginInstanceEntityType, pluginInstanceId,
                    new { workload = change.WorkloadId, field = change.Change.Field, reference = current }), cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
