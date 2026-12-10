using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Application.Secrets;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.PluginPackaging.Hosts;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

namespace Reeve.Infrastructure.Plugins;

internal sealed partial class PluginReleaseInstaller(
    ReeveDbContext db,
    ITrustedKeysSource trustedKeysSource,
    Reeve.Infrastructure.Workloads.Consent.IDeploymentConsentStore consentStore,
    IAuthorizationService authorizationService,
    IAuditWriter auditWriter,
    IPluginInstanceManager pluginInstanceManager,
    Reeve.Infrastructure.Integrations.IInstanceConfigReader rawSettingsReader,
    Reeve.Infrastructure.Integrations.IInstanceConfigWriter rawSettingsWriter,
    Reeve.Application.Secrets.ISecretProviderRegistry secretProviderRegistry,
    ISystemClock clock,
    Reeve.Application.Repositories.IRepositoryCredentialStore credentialStore,
    Reeve.Infrastructure.Repositories.RepositoryHostPolicy hostPolicy,
    IWasmHotInstaller wasmHotInstaller,
    INativePluginTypeRegistrar nativePluginTypeRegistrar,
    Pools.Pooled.PooledPartsDescriber partsDescriber,
    IClusterBus clusterBus,
    Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
    Reeve.Workloads.Core.WorkloadParameterSecretCodec workloadParameterSecretCodec,
    ILogger<PluginRepositoryService> logger,
    IActivePluginUpdates activeUpdates,
    PluginTypeActivationGate typeActivationGate,
    Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer? consentEnforcer,
    Reeve.Workloads.Abstractions.IWorkloadRequirementsService? workloadRequirements,
    Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator configWriteCoordinator,
    Runtime.PluginRuntimeRecords runtimeRecords,
    Reeve.Application.Bootstrap.ISafeModeState safeModeState,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
    Reeve.Application.Workloads.IWorkloadProviderSwitchGate providerSwitchGate,
    IDeploymentCapabilities capabilities,
    Reeve.Workloads.Abstractions.IWorkloadLifecycleService? workloadLifecycle,
    PluginRegistry? pluginRegistry,
    IOptionsMonitor<SecretReferenceOptions>? secretReferenceOptions,
    IPluginVersionPruner? versionPruner,
    IPluginArtifactRetention? artifactRetention,
    PluginsOptions options,
    IPluginInstallGate installGate,
    InstalledSignatureRevalidation signatureRevalidation,
    PluginArtifactDownloader downloader,
    PluginInstallLocks locks,
    PluginInstallWorkloadGates workloadGates,
    PluginUpdateSnapshots snapshots,
    PluginWorkloadUpdateStager stager)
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

    private static bool IsGrantIdentityConflict(DbUpdateException exception)
        => exception.InnerException is Npgsql.PostgresException { SqlState: "23505" } violation
            && violation.ConstraintName?.Contains("plugin_grants", StringComparison.Ordinal) == true;

    private async Task<InstallPluginFromRepositoryResponse> InstallInternalAsync(
        Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, bool isAutoUpdate,
        CancellationToken installLockLost, CancellationToken cancellationToken, CapabilityCaller caller = CapabilityCaller.Actor)
    {
        var repo = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken)
            ?? throw new PluginInstallFailedException(PluginRepositoryService.RepositoryNotFoundCode, $"Plugin repository '{repositoryId}' was not found.");

        var release = await db.PluginRepositoryReleases
            .FirstOrDefaultAsync(r => r.RepositoryId == repositoryId && r.Version == request.Version, cancellationToken)
            ?? throw new PluginInstallFailedException("release_not_found", $"Release '{request.Version}' not found for repository '{repo.Slug}'.");

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.install.started", PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new { repo.Slug, release.Version }),
            cancellationToken);

        ManifestDocument manifest;
        try
        {
            PluginManifestSize.Refuse(release.ManifestJson);
            manifest = PluginReleaseManifest.ParseManifest(release.ManifestJson, logger);
            PluginReleaseManifest.RefuseDeclarationProblem(manifest);
        }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new { repo.Slug, release.Version, reason = ex.Reason }),
                cancellationToken);
            throw;
        }

        try { PluginReleaseManifest.RefuseBuildsOutsideOci(manifest, repo.Provider); }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason = ex.Reason, detail = ex.Message }),
                cancellationToken);
            throw;
        }

        await workloadGates.EnforceUniformHostBuildGateAsync(actorUserId, repo, release, manifest, cancellationToken);

        if (manifest.Deployment is not null)
        {
            await providerSwitchGate.EnsureNoneAsync(cancellationToken);
        }

        if (WorkloadDeploymentConsent.DeclaresComponentImage(manifest.Deployment))
        {
            var reason = PluginRepositoryService.InvalidManifestCode;
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason, detail = "image_component_reserved_for_bundled" }),
                cancellationToken);
            throw new PluginInstallFailedException(
                reason,
                PluginRepositoryService.ComponentImageRefusal);
        }

        if (repo.Provider == PluginRepositoryProvider.Oci)
        {
            if (!Reeve.Application.Repositories.OciReference.TryParse(release.AssetDownloadUrl, out var ociRef)
                || !hostPolicy.IsHostAllowed(ociRef.Host))
            {
                var reason = "untrusted_host";
                await auditWriter.WriteAsync(
                    new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new { repo.Slug, release.Version, reason }),
                    cancellationToken);
                throw new PluginInstallFailedException(reason, "OCI registry host is not on the allowlist.");
            }
        }
        else if (!downloader.ResolveProvider(repo.Provider).IsAllowedHost(release.AssetDownloadUrl))
        {
            var reason = "untrusted_host";
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new { repo.Slug, release.Version, reason }),
                cancellationToken);
            throw new PluginInstallFailedException(reason, "Asset download URL host is not on the provider allowlist.");
        }

        var isWasm = manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Wasm;
        var entryAssetName = isWasm ? manifest.ModuleAssetName : manifest.DllAssetName;
        var entryAssetRegex = isWasm ? PluginReleaseManifest.ModuleAssetNameRegex : PluginReleaseManifest.DllAssetNameRegex;
        if (string.IsNullOrEmpty(entryAssetName) || !entryAssetRegex.IsMatch(entryAssetName))
        {
            var reason = "invalid_asset_name";
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new { repo.Slug, release.Version, reason }),
                cancellationToken);
            throw new PluginInstallFailedException(reason, $"entry asset name '{entryAssetName}' does not match the required pattern for loader '{manifest.Loader}'.");
        }

        if (PluginReleaseManifest.IsReservedPluginTypeId(manifest.PluginTypeId))
        {
            var reason = "reserved_plugin_type_id";
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason, manifest.PluginTypeId }),
                cancellationToken);
            throw new PluginInstallFailedException(reason,
                $"pluginTypeId '{manifest.PluginTypeId}' is reserved: it is an api/plugins route segment or the platform's own plugin type id.");
        }

        if (Reeve.PluginPackaging.PluginTypeIdRule.IsUnroutable(manifest.PluginTypeId))
        {
            var reason = "unroutable_plugin_type_id";
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason, manifest.PluginTypeId }),
                cancellationToken);
            throw new PluginInstallFailedException(reason,
                $"pluginTypeId '{manifest.PluginTypeId}' contains '/', and every per-type route under api/plugins "
                + "binds a single path segment — no URL could address the installed plugin. "
                + "Remove the separator and re-release the plugin.");
        }

        if (Reeve.PluginPackaging.PluginTypeIdRule.ClaimsReservedStorageNamespace(manifest.PluginTypeId))
        {
            var reason = "reserved_storage_namespace";
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason, manifest.PluginTypeId }),
                cancellationToken);
            throw new PluginInstallFailedException(reason,
                $"pluginTypeId '{manifest.PluginTypeId}' contains ':' or is a dot segment. The type id is the plugin's "
                + "object-storage namespace, and ':' is reserved for the host's own namespaces. "
                + "Rename the plugin type and re-release the plugin.");
        }

        if (manifest.PluginTypeIdWasPadded)
        {
            var reason = "padded_plugin_type_id";
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason, manifest.PluginTypeId }),
                cancellationToken);
            throw new PluginInstallFailedException(reason,
                $"pluginTypeId '{manifest.PluginTypeId}' is declared with leading or trailing whitespace. "
                + "It would be stored trimmed under a different identity — strip the whitespace and re-release the plugin.");
        }

        if (PluginReleaseManifest.HostRefusal(release.ManifestJson, manifest.PluginTypeId, release.Version, hostRuntime,
                unattended: isAutoUpdate) is { } hostRefusal)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason = hostRefusal.Reason, manifest.PluginTypeId, detail = hostRefusal.Detail }),
                cancellationToken);
            throw new PluginInstallFailedException(hostRefusal.Reason, hostRefusal.Detail);
        }

        var requestedTargetInstance = request.InstanceId is { } requestedInstanceId
            ? await db.PluginInstances.FirstOrDefaultAsync(p => p.Id == requestedInstanceId, cancellationToken)
            : null;
        if (request.InstanceId is not null && (requestedTargetInstance is null
            || !string.Equals(requestedTargetInstance.PluginTypeId, manifest.PluginTypeId, StringComparison.OrdinalIgnoreCase)))
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason = "instance_not_found", requestedInstanceId = request.InstanceId }),
                cancellationToken);
            throw new PluginInstallFailedException("instance_not_found", "The requested plugin instance does not belong to this plugin type.");
        }

        if (requestedTargetInstance is { IsDeleting: true })
            throw new PluginInstanceDeletingException(requestedTargetInstance.Id);

        var typeKey = PluginInstallLocks.NormalizePluginTypeId(manifest.PluginTypeId);
        var typeInstances = (await db.PluginInstances.AsNoTracking().ToListAsync(cancellationToken))
            .Where(p => PluginInstallLocks.NormalizePluginTypeId(p.PluginTypeId) == typeKey)
            .OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Id).ToList();
        if (request.InstanceId is null && typeInstances.Count > 0)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason = PluginInstallFailedException.InstanceNotNamedReason, existingInstanceIds = typeInstances.Select(p => p.Id).ToArray() }),
                cancellationToken);
            throw new PluginInstallFailedException(PluginInstallFailedException.InstanceNotNamedReason,
                $"The plugin type '{manifest.PluginTypeId}' is already installed with instances. Installing it again updates one of them, "
                + "so the request has to name that instance (instanceId); a new instance of an installed type is created through create-instance.");
        }
        var targetInstance = requestedTargetInstance;
        if (targetInstance is not null)
        {
            try { PluginConfigHosts.RefuseInvalidOwnerValues(manifest.Permissions.Hosts, request.Config); }
            catch (PluginConfigFieldInvalidException ex)
            {
                await auditWriter.WriteAsync(
                    new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                        new { repo.Slug, release.Version, reason = "plugin_config_field_invalid", fields = ex.InvalidFields }),
                    cancellationToken);
                throw;
            }
        }

        var hasDeployment = manifest.Deployment is not null;
        var workloadRowsByInstance = new Dictionary<Guid,
            IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance>>();
        IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance> targetWorkloadRows = [];
        if (hasDeployment && targetInstance is not null)
        {
            targetWorkloadRows = await workloadInstanceRepository.ListByPluginInstanceAsync(targetInstance.Id, cancellationToken);
            workloadRowsByInstance[targetInstance.Id] = targetWorkloadRows;
        }
        var targetHasWorkloads = targetWorkloadRows.Count > 0;

        var baseline = WorkloadDeploymentConsent.ResolveUpdateBaseline(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken), manifest.PluginTypeId);
        var cheaplyEligible = WorkloadDeploymentConsent.ShouldInterceptForWorkloadUpdate(
            baseline.PreviousVersion, isUpdate: baseline.IsUpdate, release.Version, hasDeployment,
            workloadInstanceCount: 1);
        var workloadInstanceCount = 0;
        var instancesWithWorkloads = new List<PluginInstance>();
        if (cheaplyEligible)
        {
            foreach (var typeInstance in typeInstances.Where(instance => !instance.IsDeleting))
            {
                if (!workloadRowsByInstance.TryGetValue(typeInstance.Id, out var workloads))
                {
                    workloads = await workloadInstanceRepository.ListByPluginInstanceAsync(typeInstance.Id, cancellationToken);
                    workloadRowsByInstance[typeInstance.Id] = workloads;
                }
                workloadInstanceCount += workloads.Count;
                if (workloads.Count > 0)
                    instancesWithWorkloads.Add(typeInstance);
            }
        }
        var interceptForWorkloadUpdate = WorkloadDeploymentConsent.ShouldInterceptForWorkloadUpdate(
            baseline.PreviousVersion, isUpdate: baseline.IsUpdate, release.Version, hasDeployment,
            workloadInstanceCount);

        if (manifest.Deployment is { } reseedDeployment && request.DeploymentParameters is { } submittedParameters)
        {
            request = request with
            {
                DeploymentParameters = await workloadGates.ReseedOmittedReservedParametersAsync(
                    reseedDeployment, targetInstance, submittedParameters, targetWorkloadRows, cancellationToken),
            };
        }

        WorkloadSecretBindingPolicy.WorkloadChange[] workloadBindingChanges = [];
        IReadOnlyDictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters> workloadCandidates =
            new Dictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters>(StringComparer.Ordinal);
        if (manifest.Deployment is { } secretDeployment)
        {
            var secretParameters = interceptForWorkloadUpdate && !targetHasWorkloads
                ? WorkloadDeploymentParameters.EmptyDeploymentParameters
                : request.DeploymentParameters ?? WorkloadDeploymentParameters.EmptyDeploymentParameters;
            IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance> decisionRows = targetWorkloadRows;
            if (interceptForWorkloadUpdate && !targetHasWorkloads)
            {
                var decisionInstance = instancesWithWorkloads.FirstOrDefault();
                decisionRows = decisionInstance is not null
                    && workloadRowsByInstance.TryGetValue(decisionInstance.Id, out var fallbackRows)
                        ? fallbackRows
                        : [];
            }
            var priorParameters = decisionRows.Count == 0
                ? new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal)
                : WorkloadDeploymentParameters.PriorParametersByWorkload(decisionRows.Select(row =>
                    (row.WorkloadId, row.GetResolvedParameters())));
            var ambiguousKeys = WorkloadDeploymentParameters.AmbiguousExistingClaimKeys(secretDeployment);
            workloadCandidates = WorkloadSecretBindingPolicy.BuildCandidates(
                secretDeployment.Workloads, priorParameters, secretParameters, workloadParameterSecretCodec, ambiguousKeys);
            workloadBindingChanges = WorkloadSecretBindingPolicy.Changes(secretDeployment.Workloads, workloadCandidates).ToArray();
            if (workloadBindingChanges.Length > 0)
            {
                if (isAutoUpdate)
                    throw new PluginInstallFailedException(
                        "secret_binding_requires_operator",
                        "This release changes which secrets the plugin's workloads are bound to. An automatic update never "
                        + "binds a secret; install the version by hand, as a holder of secrets.bind.");
                await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.SecretsBind, cancellationToken);
            }
            foreach (var workload in secretDeployment.Workloads)
                WorkloadSecretBindingPolicy.ValidateReferences([workload], workloadCandidates[workload.Id].Candidate,
                    secretProviderRegistry, workloadParameterSecretCodec);
            if (secretReferenceOptions?.CurrentValue.RequireReferences == true && secretProviderRegistry.Providers.Count > 0)
                foreach (var workload in secretDeployment.Workloads)
                    RequireSecretReferencesPolicy.ValidateWorkloadParameters([workload], workloadCandidates[workload.Id].Candidate,
                        workloadCandidates[workload.Id].Prior, true, secretProviderRegistry);
        }

        bool deploymentRequiresApproval;
        Reeve.Domain.Workloads.ConsentedDeploymentProfile? candidateConsent = null;
        var effectiveParameters = WorkloadDeploymentParameters.EffectiveParametersByWorkload(workloadCandidates);
        var approvalProvider = await workloadGates.ResolveConsentProviderAsync(manifest.PluginTypeId, cancellationToken);
        try
        {
            (deploymentRequiresApproval, candidateConsent) = WorkloadDeploymentConsent.JudgeConsentCandidate(
                manifest.Deployment, effectiveParameters, request.DeploymentParameters,
                workloadGates.DescribeProvider(approvalProvider), isAutoUpdate);
        }
        catch (Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolutionException ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason = PluginRepositoryService.WorkloadParameterValueInvalidReason, parameter = ex.ParameterName }),
                cancellationToken);
            throw new PluginInstallFailedException(PluginRepositoryService.WorkloadParameterValueInvalidReason, ex.Message, ex);
        }
        catch (Exception ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason = "workload_privilege_determination_failed" }),
                cancellationToken);
            throw new PluginInstallFailedException(
                "workload_privilege_determination_failed",
                "Could not determine the deployment's privilege level; refusing the install fail-closed.", ex);
        }

        if (deploymentRequiresApproval && !isAutoUpdate)
        {
            var permissionCodes = await authorizationService.GetPermissionCodesAsync(actorUserId, cancellationToken);
            var callerHoldsApprove = permissionCodes.Contains(PermissionCodes.WorkloadsApprove, StringComparer.OrdinalIgnoreCase);

            var consentCoveredByPriorInstall = await workloadGates.IsConsentCoveredByPriorInstallAsync(
                repositoryId, manifest, candidateConsent, cancellationToken);

            if (caller == CapabilityCaller.Actor
                && !capabilities.IsOn(CapabilitySwitches.PrivilegedInstall)
                && !consentCoveredByPriorInstall && candidateConsent is not null
                && Reeve.Infrastructure.Workloads.Consent.PrivilegedWideningJudge.Widens(candidateConsent))
            {
                capabilities.Ensure(CapabilitySwitches.PrivilegedInstall, caller, "Consenting to a privileged workload install is refused.");
            }

            switch (WorkloadDeploymentConsent.EvaluateWorkloadApprovalGate(
                deploymentRequiresApproval: true,
                callerHoldsApprove: callerHoldsApprove,
                consentAcknowledged: request.WorkloadConsentAcknowledged,
                isAutoUpdate: false,
                consentCoveredByPriorInstall: consentCoveredByPriorInstall))
            {
                case WorkloadApprovalGateResult.MissingApprovePermission:
                    await auditWriter.WriteAsync(
                        new AuditEntry(actorUserId, "plugin.install.forbidden", PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                            new { repo.Slug, release.Version, manifest.PluginTypeId, reason = "workloads_approve_required" }),
                        cancellationToken);
                    await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.WorkloadsApprove, cancellationToken);
                    break;

                case WorkloadApprovalGateResult.MissingAcknowledgement:
                    await auditWriter.WriteAsync(
                        new AuditEntry(actorUserId, "plugin.install.forbidden", PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                            new { repo.Slug, release.Version, manifest.PluginTypeId, reason = "workload_consent_required" }),
                        cancellationToken);
                    throw new PluginInstallFailedException(
                        "workload_consent_required",
                        "This deployment requests host privileges; you must acknowledge the deployment consent panel before installing.");

                default:
                    if (!request.WorkloadConsentAcknowledged && consentCoveredByPriorInstall)
                    {
                        await auditWriter.WriteAsync(
                            new AuditEntry(actorUserId, "plugin.install.consent_covered", PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                                new { repo.Slug, release.Version, manifest.PluginTypeId, reason = "covered_by_recorded_consent" }),
                            cancellationToken);
                    }
                    break;
            }
        }

        var (effectiveCodes, effectiveTypes, effectiveHosts) = PluginReleaseManifest.DeriveEffectiveGrant(
            manifest.Permissions, request.GrantedPermissions, request.GrantedDeviceTypes, request.GrantedHosts);

        if (!isAutoUpdate)
        {
            var missingRequired = PluginReleaseManifest.MissingRequiredCodes(manifest.Permissions, effectiveCodes);
            if (missingRequired.Count > 0)
            {
                await auditWriter.WriteAsync(
                    new AuditEntry(actorUserId, "plugin.install.forbidden", PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                        new
                        {
                            repo.Slug,
                            release.Version,
                            manifest.PluginTypeId,
                            reason = PluginRequiredPermissionsMissingException.RequiredPermissionsMissingReason,
                            missing = missingRequired,
                        }),
                    cancellationToken);
                throw new PluginRequiredPermissionsMissingException(missingRequired);
            }
        }

        await workloadGates.EnforceNetworkAttachmentGateAsync(
            actorUserId, repo, release, manifest.PluginTypeId, manifest.Deployment, request, effectiveParameters, isAutoUpdate, cancellationToken);

        await workloadGates.EnforceDeploymentFeasibilityGateAsync(
            actorUserId, repo, release, manifest, isAutoUpdate, cancellationToken);

        var pluginsRoot = PluginInstalledArtifacts.ResolveInstallRoot(options);
        var targetDir = Path.Combine(pluginsRoot, repositoryId.ToString("D"), release.Version);
        var isList = manifest.Builds is not null;
        var targetPath = targetDir;
        if (!isList && !signatureRevalidation.TryEntryPathIn(release.ManifestJson, targetDir, entryAssetName, out targetPath))
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason = PluginRepositoryService.InvalidManifestCode }),
                cancellationToken);
            throw new PluginInstallFailedException(PluginRepositoryService.InvalidManifestCode, "The plugin manifest names no usable entry.");
        }

        var fullTarget = Path.GetFullPath(targetPath);
        var fullDir = Path.GetFullPath(targetDir);
        if (!isList && !fullTarget.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !fullTarget.StartsWith(fullDir + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new { repo.Slug, release.Version, reason = "invalid_asset_name" }),
                cancellationToken);
            throw new PluginInstallFailedException("invalid_asset_name", "Resolved DLL path escapes the plugin install root.");
        }

        PluginOperationAbandonedException.ThrowIfLost("its download", installLockLost);

        using var exclusiveActivation = interceptForWorkloadUpdate
            ? null
            : await typeActivationGate.EnterAsync(manifest.PluginTypeId, cancellationToken).ConfigureAwait(false);
        using var inFlightInstall = await installGate.EnterAsync(manifest.PluginTypeId, cancellationToken).ConfigureAwait(false);
        using var layerStaging = PluginLayerStaging.Create(PluginLayerStaging.ResolveRoot(options));
        var stagedPath = isList ? layerStaging.Directory : Path.Combine(layerStaging.Directory, Path.GetFileName(targetPath));

        byte[]? ociLayerBlob = null;
        try
        {
            if (repo.Provider == PluginRepositoryProvider.Oci)
            {
                var token = repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null;
                ociLayerBlob = await downloader.DownloadOciTarAndExtractAsync(release.AssetDownloadUrl, release.Sha256, token, layerStaging.Directory, stagedPath, PluginReleaseManifest.BuildEntries(manifest), cancellationToken);
            }
            else
            {
                var provider = downloader.ResolveProvider(repo.Provider);
                var token = repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null;
                var assetToken = PluginArtifactDownloader.CredentialFor(repo, release.AssetDownloadUrl, token);
                await downloader.DownloadAndVerifyAsync(release.AssetDownloadUrl, stagedPath, release.Sha256, provider, assetToken, cancellationToken);
            }
        }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new { repo.Slug, release.Version, reason = ex.Reason }),
                cancellationToken);
            throw;
        }

        var signingCandidates = PluginSigningKeyResolver.ResolveForRepository(repo, await trustedKeysSource.ReadAsync(cancellationToken));
        VerifiedBuilds? verified;
        string inspectedPath = stagedPath;
        try
        {
            verified = PluginArtifactVerification.VerifyStagedArtifact(manifest, release.ManifestJson, layerStaging.Directory, stagedPath, signingCandidates);
        }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason = ex.Reason, detail = ex.Message }),
                cancellationToken);
            throw;
        }

        if (!isWasm)
        {
            var selection = Reeve.Application.Versioning.PluginEntryResolver.Resolve(release.ManifestJson, layerStaging.Directory, hostRuntime).Entry;
            if (selection is Reeve.Application.Versioning.PluginEntry.Resolved selected)
            {
                inspectedPath = selected.EntryPath;
            }
            else if (selection is Reeve.Application.Versioning.PluginEntry.Refused entryRefusal)
            {
                await auditWriter.WriteAsync(
                    new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                        new
                        {
                            repo.Slug, release.Version, reason = entryRefusal.Reason, requiredRuntimeMajor = entryRefusal.RequiredRuntimeMajor,
                            requiredSdkVersion = entryRefusal.RequiredSdkVersion?.ToString(),
                        }),
                    cancellationToken);
                throw new PluginInstallFailedException(entryRefusal.Reason, PluginReleaseManifest.DescribeEntryRefusal(entryRefusal, hostRuntime));
            }
        }

        var (sigResult, signatureBlocksInstall) = verified is not null
            ? (verified.Signature, options.RequireSignature && verified.Signature.Status != SignatureStatus.Verified)
            : PluginArtifactVerification.ResolveInstallSignature(
                stagedPath,
                isWasm,
                release.ManifestJson,
                Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(release.ManifestJson).Signature,
                manifest.SignedBy,
                signingCandidates,
                options.RequireSignature,
                options.RequireSignatureWasm);

        if (signatureBlocksInstall)
        {
            var reason = sigResult.Reason ?? PluginRepositoryService.SignatureRequiredCode;
            var auditAction = sigResult.Status == SignatureStatus.Unsigned
                ? "plugin.signature.unsigned"
                : "plugin.signature.rejected";

            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, auditAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new
                {
                    repo.Slug,
                    release.Version,
                    reason,
                }),
                cancellationToken);

            throw new PluginInstallFailedException(PluginRepositoryService.SignatureRequiredCode,
                $"Plugin signature verification failed ({reason}). {(isWasm ? "Plugins:RequireSignatureWasm" : "Plugins:RequireSignature")} is enabled.");
        }

        var sigAuditAction = sigResult.Status switch
        {
            SignatureStatus.Verified => "plugin.signature.verified",
            SignatureStatus.Unsigned => "plugin.signature.unsigned",
            _ => "plugin.signature.rejected",
        };

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, sigAuditAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new
            {
                repo.Slug,
                release.Version,
                reason = sigResult.Reason,
            }),
            cancellationToken);

        PluginOperationAbandonedException.ThrowIfLost("writing its manifest and configuration", installLockLost);

        await File.WriteAllTextAsync(
            Path.Combine(layerStaging.Directory, InstalledPluginManifest.FileName),
            release.ManifestJson,
            cancellationToken);
        await PluginArtifactDigestMarker.WriteAsync(layerStaging.Directory, release.Sha256, cancellationToken);

        var candidateSnapshot = new PluginSnapshot(
            manifest.PluginTypeId,
            entryAssetName,
            manifest.SignedBy,
            sigResult.Status,
            sigResult.VerifyingPublicKeyMlDsa65,
            manifest.Capabilities,
            manifest.Version,
            PluginReleaseManifest.AnomalyDigest(manifest, release.Sha256),
            manifest.Loader);

        var previousSnapshot = await snapshots.BuildPreviousSnapshotAsync(repositoryId, manifest.PluginTypeId, release.Version, cancellationToken);
        var anomalies = PluginUpdateAnomalyDetector.Detect(previousSnapshot, candidateSnapshot)
            .Concat(await snapshots.SourceChangeAnomaliesAsync(repositoryId, manifest.PluginTypeId, cancellationToken))
            .ToList();
        var acknowledged = new HashSet<string>(request.AcknowledgedAnomalies ?? Array.Empty<string>(), StringComparer.Ordinal);
        var unacknowledged = anomalies.Where(a => !acknowledged.Contains(a.Code)).ToList();

        if (unacknowledged.Count > 0)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.update.anomaly_detected", PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new
                {
                    repo.Slug,
                    release.Version,
                    anomalies = anomalies.Select(a => new { a.Code, a.Severity, a.Previous, a.Candidate }),
                }),
                cancellationToken);
            throw new PluginInstallRequiresConfirmationException(
                anomalies.Select(a => new PluginInstallAnomaly(a.Code, a.Severity, a.Previous, a.Candidate)).ToList());
        }

        IReadOnlyList<PluginConfigHostFault> hostFaults = [];
        if (!isWasm)
        {
            hostFaults = await JudgeNativeDeclarationAsync(actorUserId, repo, release, manifest, inspectedPath, manifest.Declared!, cancellationToken);
        }
        else if (PluginConfigHostToken.AnyIn(manifest.Permissions.Hosts))
        {
            hostFaults = await wasmHotInstaller.ConfigHostFaultsAsync(
                isList ? Path.Combine(layerStaging.Directory, entryAssetName) : stagedPath,
                manifest.Permissions.Hosts, cancellationToken);
        }

        if (hostFaults.Count > 0)
        {
            var detail = string.Join("; ", hostFaults.Select(f => f.Message));
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason = PluginRepositoryService.InvalidManifestCode, faults = hostFaults.Select(f => f.Code.ToString()), detail }),
                cancellationToken);
            throw new PluginInstallFailedException(PluginRepositoryService.InvalidManifestCode, $"Manifest 'hosts': {detail}");
        }

        if (anomalies.Count > 0)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.confirmed", PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new
                {
                    repo.Slug,
                    release.Version,
                    acknowledged = anomalies.Select(a => a.Code),
                }),
                cancellationToken);
        }

        IReadOnlyDictionary<string, string>? priorConfig = null;
        IReadOnlyDictionary<string, string>? configToStore = null;
        IReadOnlyCollection<Reeve.PluginAbstractions.PluginConfigField>? targetSchema = null;
        if (targetInstance is not null && request.Config is { Count: > 0 })
        {
            targetSchema = pluginRegistry?.Find(targetInstance.PluginTypeId)?.ConfigurationSchema ?? [];
        }

        if (targetInstance is not null && request.Config is { Count: > 0 })
        {
            await configWriteCoordinator.ExecuteAsync(targetInstance.Id, async (persistedNames, ct) =>
            {
                priorConfig = await rawSettingsReader.GetRawInstanceConfigAsync(targetInstance.Id, ct);
                IReadOnlyDictionary<string, string> priorReadableConfig = new Dictionary<string, string>();
                if (secretReferenceOptions?.CurrentValue.RequireReferences == true && secretProviderRegistry.Providers.Count > 0)
                    priorReadableConfig = (await rawSettingsReader.GetInstanceConfigForEditAsync(targetInstance.Id, ct)).Config;
                var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in request.Config)
                {
                    priorConfig.TryGetValue(key, out var stored);
                    var result = SecretReferenceMerge.Merge(stored, value);
                    if (result.StoredValue is not null) merged[key] = result.StoredValue;
                }
                configToStore = merged;
                if (SecretReferenceMerge.HasBindingChanges(
                        SecretReferenceMerge.WithNullableValues(priorConfig), SecretReferenceMerge.WithNullableValues(merged)))
                    await authorizationService.EnsurePermissionAsync(actorUserId, Reeve.Domain.Permissions.PermissionCodes.SecretsBind, ct);
                var fields = SecretBearingFields.Of(targetSchema, persistedNames);
                RequireSecretReferencesPolicy.ValidateSubmittedValues(merged, fields.Names,
                    secretReferenceOptions?.CurrentValue.RequireReferences == true, secretProviderRegistry,
                    priorConfig, priorReadableConfig);
                foreach (var pair in merged.Where(pair => SecretReferenceParser.IsReference(pair.Value)))
                    SecretReferenceBindingPolicy.Validate(pair.Value, pair.Key, targetSchema ?? [], secretProviderRegistry,
                        fields.Names);
                await db.SaveChangesAsync(ct);
                await rawSettingsWriter.SaveRawInstanceConfigAsync(targetInstance.Id, merged,
                    fields.Names, clock.UtcNow, ct);
            }, cancellationToken);
            foreach (var key in priorConfig!.Keys.Union(configToStore!.Keys, StringComparer.OrdinalIgnoreCase))
            {
                var previous = priorConfig.TryGetValue(key, out var stored) ? stored : null;
                var current = configToStore.TryGetValue(key, out var submitted) ? submitted : null;
                if (string.Equals(previous, current, StringComparison.Ordinal)) continue;
                if (SecretReferenceParser.IsReference(previous))
                    await auditWriter.WriteAsync(new AuditEntry(actorUserId, "secrets.unbind", PluginRepositoryService.PluginInstanceEntityType, targetInstance.Id, new { field = key, reference = previous }), cancellationToken);
                if (SecretReferenceParser.IsReference(current))
                    await auditWriter.WriteAsync(new AuditEntry(actorUserId, "secrets.bind", PluginRepositoryService.PluginInstanceEntityType, targetInstance.Id, new { field = key, reference = current }), cancellationToken);
            }
        }
        else
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        PluginOperationAbandonedException.ThrowIfLost("committing its record", installLockLost);

        try
        {
            await downloader.PutInstalledArtifactAsync(release, stagedPath, ociLayerBlob, cancellationToken);
        }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new { repo.Slug, release.Version, reason = ex.Reason }),
                cancellationToken);
            throw;
        }

        layerStaging.Promote(targetDir);
        PluginInstalledArtifacts.TrySetRestrictivePosixPermissions(targetDir);

        var existingGrant = Reeve.Domain.Entities.DeploymentGrantPrecedence.ForSource(
            await db.PluginGrants.Where(g => g.RepositoryId == repositoryId).ToListAsync(cancellationToken),
            repositoryId, manifest.PluginTypeId);

        PluginGrant grantForConsent;
        PluginGrantBeforeStagedUpdate? grantBeforeStagedUpdate = null;
        if (existingGrant is null)
        {
            var freshGrant = new PluginGrant(
                repositoryId, manifest.PluginTypeId, effectiveCodes, effectiveTypes, effectiveHosts, clock.UtcNow,
                installedVersion: interceptForWorkloadUpdate ? null : release.Version);
            db.PluginGrants.Add(freshGrant);
            grantForConsent = freshGrant;
        }
        else if (interceptForWorkloadUpdate)
        {
            grantBeforeStagedUpdate = existingGrant.SetGrantsForUpdate(
                effectiveCodes, effectiveTypes, effectiveHosts, release.Version, clock.UtcNow);
            grantForConsent = existingGrant;
        }
        else
        {
            existingGrant.SetGrants(effectiveCodes, effectiveTypes, effectiveHosts, clock.UtcNow);
            existingGrant.SetInstalledVersion(release.Version, clock.UtcNow);
            grantForConsent = existingGrant;
        }

        if (!interceptForWorkloadUpdate)
        {
            await PluginInstallationWriter.UpsertAsync(
                db, repositoryId, manifest.PluginTypeId, release.Version, actorUserId, clock.UtcNow,
                cancellationToken, sigResult.Status, sigResult.VerifyingPublicKeyMlDsa65,
                release.Sha256, release.ManifestJson, auditWriter);
            await PluginInstallationWriter.RetireOtherSourcesAsync(db, repositoryId, manifest.PluginTypeId, cancellationToken);
        }
        else
        {
            await PluginInstallationWriter.StageVerdictAsync(
                db, repositoryId, manifest.PluginTypeId, release.Version,
                sigResult.Status, sigResult.VerifyingPublicKeyMlDsa65, cancellationToken);
        }

        if (WorkloadDeploymentConsent.ShouldRecordConsentedProfile(
                manifest.Deployment is not null, interceptForWorkloadUpdate, isAutoUpdate, deploymentRequiresApproval,
                grantForConsent))
        {
            try
            {
                var recordedConsent = await consentStore.GetProfileAsync(
                    grantForConsent.RepositoryId, grantForConsent.PluginTypeId, cancellationToken);
                var recordable = workloadRequirements is null
                    ? candidateConsent!.Workloads
                    : await SiblingConsentJoin.RecordableAsync(
                        candidateConsent!.Workloads, recordedConsent?.Workloads,
                        typeInstances.Where(other => other.Id != targetInstance?.Id).Select(other => other.Id).ToArray(),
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
                    manifest.PluginTypeId);
            }
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsGrantIdentityConflict(ex))
        {
            throw new PluginInstallFailedException(
                PluginRepositoryService.InstallInProgressReason,
                $"Another install of '{manifest.PluginTypeId}' committed its grant first. Nothing was granted here — try again.",
                ex);
        }

        cancellationToken = CancellationToken.None;

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.permissions.granted", PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new
            {
                repo.Slug,
                release.Version,
                manifest.PluginTypeId,
                grantedCodes = effectiveCodes,
                grantedDeviceTypes = effectiveTypes,
                grantedHosts = effectiveHosts,
            }),
            cancellationToken);
        await clusterBus.PublishAsync(
            Reeve.Application.Abstractions.ClusterChannels.WorkloadReconcileRequest,
            new Reeve.Workloads.Abstractions.WorkloadReconcileRequestMessage(
                InstanceId: null, Reason: "ConsentChanged"),
            cancellationToken);

        if (interceptForWorkloadUpdate)
        {
            InstallPluginFromRepositoryResponse staged;
            try
            {
                staged = await StageInterceptedUpdateAsync();
            }
            catch (Exception ex) when (grantBeforeStagedUpdate is not null && ex is not PluginOperationAbandonedException)
            {
                await StagedUpdateGrant.UndoUnlessStartedAsync(grantForConsent, grantBeforeStagedUpdate, activeUpdates,
                    ct => db.SaveChangesAsync(ct),
                    auditWriter, actorUserId, release.Version, logger);
                throw;
            }

            if (staged.WorkloadUpdateIntentId is null && grantBeforeStagedUpdate is not null)
                await StagedUpdateGrant.UndoUnlessStartedAsync(grantForConsent, grantBeforeStagedUpdate, activeUpdates,
                    ct => db.SaveChangesAsync(ct),
                    auditWriter, actorUserId, release.Version, logger);

            return staged;

            async Task<InstallPluginFromRepositoryResponse> StageInterceptedUpdateAsync()
            {
                var updatedInstance = targetHasWorkloads
                    ? targetInstance!
                    : instancesWithWorkloads.FirstOrDefault() ?? throw new InvalidOperationException(
                    "A deployment-bearing update was intercepted, but no instance of the plugin type has workloads.");

                await IncrementInstallCountAsync(repo.Id, release.Version, cancellationToken);

                IReadOnlyDictionary<string, string?>? operatorParameters = targetHasWorkloads
                    ? WorkloadDeploymentParameters.CanonicalDeploymentParameters(request.DeploymentParameters)
                    : null;
                var adoptedResourceWorkloadIds = targetHasWorkloads
                    ? request.AdoptDeclaredResourceWorkloadIds
                    : null;
                var cohortMembers = instancesWithWorkloads
                    .OrderBy(instance => instance.Id == updatedInstance.Id ? 0 : 1)
                    .ToArray();
                JudgedWorkloadUpdate? judged;
                UpdateStaging staging;
                if (cohortMembers.Length > 1)
                {
                    var memberJudgements = new List<(PluginInstance Instance, JudgedWorkloadUpdate Judged,
                        IReadOnlyDictionary<string, string?>? Parameters, IReadOnlyList<string>? Adoptions)>();
                    foreach (var member in cohortMembers)
                    {
                        var isClickedMember = member.Id == updatedInstance.Id;
                        var parameters = isClickedMember ? operatorParameters : null;
                        var adoptions = isClickedMember ? adoptedResourceWorkloadIds : null;
                        var memberJudged = await stager.JudgeWorkloadUpdateAsync(
                            actorUserId, repo, release, manifest, member, grantForConsent, parameters,
                            adoptions, isAutoUpdate, cancellationToken, joinTypeRequirements: false);
                        if (memberJudged is null)
                        {
                            return new InstallPluginFromRepositoryResponse(
                                manifest.PluginTypeId, release.Version, targetPath,
                                RequiresRestart: false, WorkloadUpdateIntentId: null);
                        }

                        memberJudgements.Add((member, memberJudged, parameters, adoptions));
                    }

                    var combinedRequirements = TypeWorkloadRequirementsJoin.JoinJudgedMembers(
                        memberJudgements.Select(member => member.Judged.Required).ToArray(),
                        manifest.PluginTypeId, logger);
                    judged = memberJudgements[0].Judged with { Required = combinedRequirements };
                    staging = await stager.InitiateWorkloadUpdateCohortAsync(
                        actorUserId, repo, release, repositoryId, manifest.PluginTypeId, release.Version, updatedInstance.Id,
                        memberJudgements, operatorParameters, adoptedResourceWorkloadIds, grantForConsent, judged.Required,
                        candidateConsent?.AttachmentNames ?? WorkloadDeploymentConsent.NoAttachmentNames, isAutoUpdate, cancellationToken);
                }
                else
                {
                    judged = await stager.JudgeWorkloadUpdateAsync(
                        actorUserId, repo, release, manifest, updatedInstance, grantForConsent, operatorParameters,
                        adoptedResourceWorkloadIds, isAutoUpdate, cancellationToken);
                    if (judged is null)
                    {
                        return new InstallPluginFromRepositoryResponse(
                            manifest.PluginTypeId, release.Version, targetPath,
                            RequiresRestart: false, WorkloadUpdateIntentId: null);
                    }

                    staging = await stager.InitiateWorkloadUpdateAsync(
                        actorUserId, repositoryId, manifest.PluginTypeId, release.Version, updatedInstance.Id, judged,
                        operatorParameters, adoptedResourceWorkloadIds, isAutoUpdate,
                        instancesWithWorkloads.Select(instance => instance.Id).ToArray(), cancellationToken);
                }

                if (staging.Answer == UpdateStagingAnswer.AlreadyInstalled)
                {
                    await auditWriter.WriteAsync(
                        new AuditEntry(actorUserId, "plugin.install.already_installed", PluginRepositoryService.PluginInstanceEntityType, updatedInstance.Id, new
                        {
                            repo.Slug,
                            release.Version,
                            manifest.PluginTypeId,
                            isAutoUpdate,
                        }),
                        cancellationToken);

                    return new InstallPluginFromRepositoryResponse(
                        manifest.PluginTypeId, release.Version, targetPath,
                        RequiresRestart: false, WorkloadUpdateIntentId: null);
                }

                if (PluginWorkloadUpdateStager.RefusalFor(staging, manifest.PluginTypeId, release.Version) is { } refusal)
                {
                    await auditWriter.WriteAsync(
                        new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                            new { repo.Slug, release.Version, manifest.PluginTypeId, reason = refusal.Reason, answer = staging.Answer.ToString() }),
                        cancellationToken);
                    throw refusal;
                }

                var initiation = staging.Initiation!;

                if (initiation.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.AlreadyInProgress
                    && initiation.SubmittedParametersDiffer)
                {
                    await auditWriter.WriteAsync(
                        new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                            new { repo.Slug, release.Version, manifest.PluginTypeId, reason = PluginRepositoryService.UpdateAlreadyInProgressReason }),
                        cancellationToken);

                    throw new PluginInstallFailedException(
                        PluginRepositoryService.UpdateAlreadyInProgressReason,
                        "An update of this plugin is already running with different deployment parameters. Wait for it to "
                        + "finish, or abandon it before its roll starts, before submitting new parameter values. If its roll is "
                        + "halted, the roll has to be retried or given up first, and the update has to end after that.");
                }

                if (initiation.Outcome is Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.Refused
                    or Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.PreconditionFailed)
                {
                    var failedReason = initiation.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.Refused
                        ? PluginRepositoryService.WorkloadUpdateRefusedReason
                        : PluginRepositoryService.DeploymentInfeasibleReason;
                    await auditWriter.WriteAsync(
                        new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                            new { repo.Slug, release.Version, manifest.PluginTypeId, reason = failedReason }),
                        cancellationToken);

                    throw new PluginInstallFailedException(
                        failedReason,
                        initiation.RefusalMessage ?? "The candidate release cannot be applied to the installed deployment.");
                }

                if (cohortMembers.Length == 1
                    && initiation.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.Started)
                {
                    await stager.RecordUpdateConsentAsync(grantForConsent, judged.Required, candidateConsent?.AttachmentNames ?? WorkloadDeploymentConsent.NoAttachmentNames, onlyMissing: isAutoUpdate, cancellationToken);
                }

                if (initiation.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.Started
                    && workloadBindingChanges.Length > 0)
                    await workloadGates.AuditWorkloadBindingChangesAsync(actorUserId, updatedInstance.Id, workloadBindingChanges, cancellationToken);

                await auditWriter.WriteAsync(
                    new AuditEntry(actorUserId, "plugin.update.workload_intent_started", PluginRepositoryService.PluginInstanceEntityType, updatedInstance.Id, new
                    {
                        repo.Slug,
                        release.Version,
                        manifest.PluginTypeId,
                        isAutoUpdate,
                        outcome = initiation.Outcome.ToString(),
                        intentId = initiation.IntentId,
                    }),
                    cancellationToken);

                PluginWorkloadUpdateStager.LogDeploymentUpdateRouted(
                    logger,
                    manifest.PluginTypeId,
                    release.Version,
                    updatedInstance.Id,
                    isAutoUpdate,
                    initiation.Outcome,
                    initiation.IntentId);

                return new InstallPluginFromRepositoryResponse(
                    manifest.PluginTypeId, release.Version, targetPath,
                    RequiresRestart: false, WorkloadUpdateIntentId: initiation.IntentId);
            }
        }

        if (targetInstance is not null && workloadLifecycle is not null && manifest.Deployment is not null)
        {
            var willApplyParameters = request.DeploymentParameters is { Count: > 0 };
            var materializeParameters = willApplyParameters
                ? WorkloadDeploymentParameters.FilterAmbiguousRestoreBindings(manifest.Deployment, request.DeploymentParameters!)
                : null;
            var materialized = false;
            try
            {
                var materializeOutcome = consentEnforcer is null
                    ? (Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome?)null
                    : (await consentEnforcer.MaterializeAsync(
                        targetInstance.Id,
                        materializeParameters ?? WorkloadDeploymentParameters.EmptyDeploymentParameters,
                        suppressReconcileNudge: willApplyParameters,
                        CancellationToken.None)).Outcome;
                materialized = materializeOutcome == Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome.Materialized;
                if (materializeOutcome == Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome.Held && willApplyParameters)
                {
                    logger.LogWarning(
                        "A provider switch became pending while plugin instance {InstanceId} was being installed, so its workloads were not materialized and the restore bindings were not applied; the retained volumes stay retained and can be re-attached once the switch completes.",
                        targetInstance.Id);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Materializing deployment workloads for installed plugin instance {InstanceId} failed (best-effort); the consent enforcer will converge them.",
                    targetInstance.Id);
            }

            if (willApplyParameters && materialized)
            {
                var appliedWorkloads = await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
                    workloadInstanceRepository, workloadLifecycle, targetInstance.Id, manifest.Deployment,
                    request.DeploymentParameters!, workloadCandidates, logger, CancellationToken.None);
                var auditedChanges = workloadBindingChanges.Where(change => appliedWorkloads.Contains(change.WorkloadId)).ToArray();
                await workloadGates.AuditWorkloadBindingChangesAsync(actorUserId, targetInstance.Id, auditedChanges, CancellationToken.None);
            }
        }

        if (manifest.Deployment is not null && consentEnforcer is not null)
        {
            try
            {
                await consentEnforcer.EnforceModuleAsync(manifest.PluginTypeId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Enforcing consent for plugin type '{PluginTypeId}' after install failed (best-effort).",
                    manifest.PluginTypeId);
            }
        }

        NativeHotLoadResult hotLoad;
        if (isWasm)
        {
            WasmHotActivation? activation = null;
            string? hostFailure = null;
            try
            {
                activation = await wasmHotInstaller.RegisterAndActivateFromDirectoryAsync(targetDir, release.Version, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                hostFailure = "the activation was cancelled";
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Plugin install: WASM hot-registration failed for {PluginTypeId}; a restart is required.",
                    manifest.PluginTypeId);
                hostFailure = ex.Message;
            }

            hotLoad = PluginHotActivation.JudgeWasmInstall(
                pluginInstanceManager, targetInstance?.Id, release.Version, activation, hostFailure,
                stopping: runtimeRecords.IsStopping, logger);
        }
        else
        {
            Runtime.ActivationCall? registration = null;
            NativeRegisterOutcome? preparedParts = null;
            var registrationSubject = new Runtime.FaultSubject.Registration(manifest.PluginTypeId);
            try
            {
                var nativeRegistration = await nativePluginTypeRegistrar.RegisterFromDirectoryAsync(targetDir, release.Version, cancellationToken);
                registration = nativeRegistration?.Call;
                preparedParts = nativeRegistration is { SwapsParts: true } ? nativeRegistration : null;
                if (nativeRegistration is not ({ Registered: true } or { Instanceless: true, SwapsParts: true }))
                {
                    logger.LogWarning(
                        "Plugin install: native type '{PluginTypeId}' was not hot-registered ({Reason}); it will not appear in the plugin-type catalogue until the backend restarts.",
                        manifest.PluginTypeId, nativeRegistration?.DeclineReason ?? "no_outcome");
                    if (nativeRegistration is { UpgradeHostCures: true })
                        await auditWriter.WriteAsync(new AuditEntry(actorUserId, "plugin.load.rejected", "PluginType",
                            null, new { pluginTypeId = manifest.PluginTypeId, reason = nativeRegistration.DeclineReason }),
                            cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                LogNativeHotRegistrationCancelled(logger, manifest.PluginTypeId);
                registration = new Runtime.ActivationCall(Runtime.CallKind.Registration, registrationSubject, new Runtime.CallResult.Cancelled());
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Plugin install: hot-registering native type '{PluginTypeId}' threw (best-effort); the install itself succeeded and the type will appear after the next backend restart.",
                    manifest.PluginTypeId);
                registration = new Runtime.ActivationCall(
                    Runtime.CallKind.Registration, registrationSubject, new Runtime.CallResult.Failed(ex.Message, null));
            }

            if (registration is { Result: Runtime.CallResult.Ok })
                await wasmHotInstaller.MigrateSensitiveConfigurationBestEffortAsync(
                    manifest.PluginTypeId, cancellationToken);

            hotLoad = await PluginHotActivation.HotLoadNativeInstancesAsync(
                pluginInstanceManager, typeInstances.Select(p => p.Id), typeInstances.Where(p => p.IsEnabled).Select(p => p.Id),
                manifest.PluginTypeId, release.Version, registration, logger, cancellationToken,
                inSafeMode: safeModeState.IsActive, stopping: runtimeRecords.IsStopping,
                afterLoads: preparedParts is null
                    ? null
                    : loads => NativeActivationTail.AfterAsync(preparedParts, loads, cancellationToken));
        }

        await TryIncrementInstallCountAsync(repo.Id, release.Version, cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.install.succeeded", PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new
            {
                repo.Slug,
                release.Version,
                manifest.PluginTypeId,
                assemblyPath = targetPath,
            }),
            cancellationToken);

        var (requiresRestart, hostUpgradeReason, artifactRejectedReason) = PluginHotActivation.ResponseFields(hotLoad);
        return new InstallPluginFromRepositoryResponse(
            manifest.PluginTypeId, release.Version, targetPath,
            RequiresRestart: requiresRestart,
            HostUpgradeReason: hostUpgradeReason,
            ArtifactRejectedReason: artifactRejectedReason);
    }

    private async Task TryIncrementInstallCountAsync(Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        try
        {
            await IncrementInstallCountAsync(repositoryId, version, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Plugin install: bumping the install count for repository {RepositoryId} version {Version} failed (best-effort); the install itself succeeded.",
                repositoryId, version);
        }
    }

    public async Task IncrementInstallCountAsync(Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO integration.plugin_install_counts ("RepositoryId", "Version", "Count")
             VALUES ({repositoryId}, {version}, 1)
             ON CONFLICT ("RepositoryId", "Version")
             DO UPDATE SET "Count" = integration.plugin_install_counts."Count" + 1
             """, cancellationToken);
    }

    private async Task<IReadOnlyList<PluginConfigHostFault>> JudgeNativeDeclarationAsync(
        Guid actorUserId, PluginRepository repo, PluginRepositoryRelease release, ManifestDocument manifest,
        string stagedPath, Reeve.PluginPackaging.Declarations.PluginDeclaration declared, CancellationToken cancellationToken)
    {
        var parts = declared.Parts;

        async Task<PluginInstallFailedException> RefusalAsync(string reason, string problem, string detail)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id,
                    new { repo.Slug, release.Version, reason, detail }),
                cancellationToken);
            return new PluginInstallFailedException(reason, problem);
        }

        if (declared.Factory is null && parts.Blocks.Count == 0 && parts.Triggers.Count == 0 && parts.AlertSubscribers.Count == 0)
        {
            throw await RefusalAsync(
                Catalogue.NativePluginRefusals.NothingDeclared,
                Catalogue.NativePluginRefusals.NothingDeclaredProblem(manifest.PluginTypeId),
                "no plugin type, block, trigger or alert subscriber");
        }

        var described = partsDescriber.Describe(
            new Pools.Pooled.PooledPartsOwner(manifest.PluginTypeId, stagedPath, manifest.Version, manifest.Permissions, declared));
        if (described.Refused.Count > 0)
        {
            throw await RefusalAsync(
                Catalogue.NativePluginRefusals.BlockDeclarationRefused,
                Catalogue.NativePluginRefusals.BlockDeclarationRefusedProblem(manifest.PluginTypeId, manifest.Version, described.RefusedBlocks.Select(block => (block.BlockTypeId, block.Reason))),
                string.Join("; ", described.RefusedBlocks.Select(block => $"{block.BlockTypeId} ({block.Reason})")));
        }

        if (described.RefusedParts.Count > 0)
        {
            throw await RefusalAsync(
                Reeve.PluginPackaging.PluginManifestReasons.InvalidDeclaration,
                Catalogue.NativePluginRefusals.PartsRefusedProblem(manifest.PluginTypeId, manifest.Version, described.RefusedParts),
                string.Join("; ", described.RefusedParts));
        }

        return PluginConfigHostToken.AnyIn(manifest.Permissions.Hosts)
            ? PluginConfigHostToken.DeclaredFaults(declared.Factory, manifest.PluginTypeId, manifest.Permissions.Hosts)
            : [];
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin install: hot-registering native type '{PluginTypeId}' was cancelled; the type will appear after the next backend restart.")]
    private static partial void LogNativeHotRegistrationCancelled(ILogger logger, string pluginTypeId);
}
