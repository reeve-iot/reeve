using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
using Reeve.Infrastructure.Workloads;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using WorkloadInstance = Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginInstallAdmission(
    ReeveDbContext db,
    IAuthorizationService authorizationService,
    IAuditWriter auditWriter,
    Reeve.Infrastructure.Repositories.RepositoryHostPolicy hostPolicy,
    ISecretProviderRegistry secretProviderRegistry,
    Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
    Reeve.Workloads.Core.WorkloadParameterSecretCodec workloadParameterSecretCodec,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
    Reeve.Application.Workloads.IWorkloadProviderSwitchGate providerSwitchGate,
    IDeploymentCapabilities capabilities,
    IOptionsMonitor<SecretReferenceOptions>? secretReferenceOptions,
    ILogger<PluginRepositoryService> logger,
    PluginsOptions options,
    InstalledSignatureRevalidation signatureRevalidation,
    PluginArtifactDownloader downloader,
    PluginInstallWorkloadGates workloadGates)
{
    private static readonly (Func<ManifestDocument, bool> Applies, string Reason, Func<string, string> Problem)[] PluginTypeIdRules =
    [
        (manifest => PluginReleaseManifest.IsReservedPluginTypeId(manifest.PluginTypeId),
            "reserved_plugin_type_id",
            pluginTypeId => $"pluginTypeId '{pluginTypeId}' is reserved: it is an api/plugins route segment or the platform's own plugin type id."),
        (manifest => Reeve.PluginPackaging.PluginTypeIdRule.IsUnroutable(manifest.PluginTypeId),
            "unroutable_plugin_type_id",
            pluginTypeId => $"pluginTypeId '{pluginTypeId}' contains '/', and every per-type route under api/plugins "
                + "binds a single path segment — no URL could address the installed plugin. "
                + "Remove the separator and re-release the plugin."),
        (manifest => Reeve.PluginPackaging.PluginTypeIdRule.ClaimsReservedStorageNamespace(manifest.PluginTypeId),
            "reserved_storage_namespace",
            pluginTypeId => $"pluginTypeId '{pluginTypeId}' contains ':' or is a dot segment. The type id is the plugin's "
                + "object-storage namespace, and ':' is reserved for the host's own namespaces. "
                + "Rename the plugin type and re-release the plugin."),
        (manifest => manifest.PluginTypeIdWasPadded,
            "padded_plugin_type_id",
            pluginTypeId => $"pluginTypeId '{pluginTypeId}' is declared with leading or trailing whitespace. "
                + "It would be stored trimmed under a different identity — strip the whitespace and re-release the plugin."),
        (manifest => !PluginTypeIdForm.IsCanonical(manifest.PluginTypeId),
            "non_canonical_plugin_type_id",
            pluginTypeId => $"pluginTypeId '{pluginTypeId}' is not canonical: {PluginTypeIdForm.Rule}. "
                + $"Declare it as '{pluginTypeId.Trim().ToLowerInvariant()}' and re-release the plugin."),
    ];

    public async Task<PluginInstallAttempt> AdmitAsync(
        Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, bool isAutoUpdate,
        CapabilityCaller caller, CancellationToken installLockLost, CancellationToken cancellationToken)
    {
        var attempt = await OpenAsync(actorUserId, repositoryId, request, isAutoUpdate, caller, installLockLost, cancellationToken);
        await RefuseReleaseAsync(attempt, cancellationToken);
        await ResolveInstancesAsync(attempt, cancellationToken);
        await ResolveWorkloadsAsync(attempt, cancellationToken);
        await JudgeSecretBindingsAsync(attempt, cancellationToken);
        await JudgeConsentAsync(attempt, cancellationToken);
        await RefusePoolAsync(attempt, cancellationToken);
        await EnforceApprovalGateAsync(attempt, cancellationToken);
        await DeriveGrantAsync(attempt, cancellationToken);
        await workloadGates.EnforceNetworkAttachmentGateAsync(
            actorUserId, attempt.Repo, attempt.Release, attempt.Manifest.PluginTypeId, attempt.Manifest.Deployment, attempt.Request,
            attempt.EffectiveParameters, isAutoUpdate, cancellationToken);
        await workloadGates.EnforceDeploymentFeasibilityGateAsync(
            actorUserId, attempt.Repo, attempt.Release, attempt.Manifest, isAutoUpdate, cancellationToken);
        await ResolveTargetPathAsync(attempt, cancellationToken);
        return attempt;
    }

    private async Task<PluginInstallAttempt> OpenAsync(
        Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, bool isAutoUpdate,
        CapabilityCaller caller, CancellationToken installLockLost, CancellationToken cancellationToken)
    {
        var repo = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken)
            ?? throw new PluginInstallFailedException(PluginRepositoryService.RepositoryNotFoundCode, $"Plugin repository '{repositoryId}' was not found.");

        var release = await db.PluginRepositoryReleases
            .FirstOrDefaultAsync(r => r.RepositoryId == repositoryId && r.Version == request.Version, cancellationToken)
            ?? throw new PluginInstallFailedException("release_not_found", $"Release '{request.Version}' not found for repository '{repo.Slug}'.");

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.install.started", PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new { repo.Slug, release.Version }),
            cancellationToken);

        try
        {
            PluginManifestSize.Refuse(release.ManifestJson);
            var manifest = PluginReleaseManifest.ParseManifest(release.ManifestJson, logger);
            PluginReleaseManifest.RefuseDeclarationProblem(manifest);
            return new PluginInstallAttempt(actorUserId, repo, release, manifest, request, isAutoUpdate, caller, installLockLost);
        }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, PluginRepositoryService.InstallFailedAction, PluginRepositoryService.RepositoryReleaseEntityType, release.Id, new { repo.Slug, release.Version, reason = ex.Reason }),
                cancellationToken);
            throw;
        }
    }

    private async Task RefuseReleaseAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        try { PluginReleaseManifest.RefuseBuildsOutsideOci(manifest, repo.Provider); }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { repo.Slug, release.Version, reason = ex.Reason, detail = ex.Message }),
                cancellationToken);
            throw;
        }

        await workloadGates.EnforceUniformHostBuildGateAsync(attempt.ActorUserId, repo, release, manifest, cancellationToken);

        if (manifest.Deployment is not null)
        {
            await providerSwitchGate.EnsureNoneAsync(cancellationToken);
        }

        if ((NotOfferedWorkloadSurface.RefusalFor(manifest.Deployment) ?? NotOfferedWorkloadSurface.RefusalFor(attempt.Request.DeploymentParameters)) is { } notOffered)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { repo.Slug, release.Version, reason = NotOfferedWorkloadSurface.NotOfferedCode, detail = notOffered }),
                cancellationToken);
            throw new PluginInstallFailedException(NotOfferedWorkloadSurface.NotOfferedCode, notOffered);
        }

        if (WorkloadDeploymentConsent.DeclaresComponentImage(manifest.Deployment))
        {
            var reason = PluginRepositoryService.InvalidManifestCode;
            await auditWriter.WriteAsync(
                attempt.Failed(new { repo.Slug, release.Version, reason, detail = "image_component_reserved_for_bundled" }),
                cancellationToken);
            throw new PluginInstallFailedException(reason, PluginRepositoryService.ComponentImageRefusal);
        }

        await RefuseUntrustedHostAsync(attempt, cancellationToken);
        await RefuseEntryAssetAsync(attempt, cancellationToken);
        await RefusePluginTypeIdAsync(attempt, cancellationToken);
        await RefuseHostRuntimeAsync(attempt, cancellationToken);
    }

    private async Task RefusePoolAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var pools = await db.PluginPools.AsNoTracking().Select(pool => new { pool.Id, pool.IsDefault }).ToListAsync(cancellationToken);
        if (pools.Count == 0)
        {
            await RefusePlacementAsync(
                attempt, PluginInstallFailedException.NoPluginPoolReason,
                "Plugins cannot be installed or updated while no plugin pool exists. Create a pool in Settings > Plugins > Pools, run its process and make it the default.",
                cancellationToken);
        }

        if (attempt.IsWasm)
        {
            return;
        }

        var typeId = attempt.Manifest.PluginTypeId;
        var current = await db.PluginPoolAssignments.AsNoTracking()
            .Where(assignment => assignment.PluginTypeId == typeId)
            .Select(assignment => assignment.PoolId)
            .SingleOrDefaultAsync(cancellationToken);
        var requested = attempt.Request.PoolId;
        if (current is not null)
        {
            if (requested is not null && !string.Equals(requested, current, StringComparison.Ordinal))
            {
                await RefusePlacementAsync(
                    attempt, PluginInstallFailedException.InstallPoolDiffersReason,
                    $"The plugin type '{typeId}' runs in the pool '{current}'. An update keeps its pool; move the type in Settings > Plugins > Pools.",
                    cancellationToken);
            }

            return;
        }

        var target = requested ?? pools.SingleOrDefault(pool => pool.IsDefault)?.Id;
        if (requested is not null && pools.All(pool => !string.Equals(pool.Id, requested, StringComparison.Ordinal)))
        {
            await RefusePlacementAsync(
                attempt, PluginInstallFailedException.InstallPoolUnknownReason, $"The pool '{requested}' does not exist.", cancellationToken);
        }

        if (target is null)
        {
            await RefusePlacementAsync(
                attempt, PluginInstallFailedException.InstallPoolRequiredReason,
                $"No plugin pool is the default, so installing the native plugin type '{typeId}' needs the pool it runs in. Choose a pool, or make a pool the default in Settings > Plugins > Pools.",
                cancellationToken);
        }

        attempt.PlacementPoolId = target;
    }

    private async Task RefusePlacementAsync(PluginInstallAttempt attempt, string reason, string message, CancellationToken cancellationToken)
    {
        await auditWriter.WriteAsync(
            attempt.Failed(new { attempt.Repo.Slug, attempt.Release.Version, reason, detail = message }),
            cancellationToken);
        throw new PluginInstallFailedException(reason, message);
    }

    private async Task RefuseUntrustedHostAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var (repo, release) = (attempt.Repo, attempt.Release);
        var isOci = repo.Provider == PluginRepositoryProvider.Oci;
        var allowed = isOci
            ? Reeve.Application.Repositories.OciReference.TryParse(release.AssetDownloadUrl, out var ociRef) && hostPolicy.IsHostAllowed(ociRef.Host)
            : downloader.ResolveProvider(repo.Provider).IsAllowedHost(release.AssetDownloadUrl);
        if (allowed)
            return;

        var reason = "untrusted_host";
        await auditWriter.WriteAsync(attempt.Failed(attempt.Refusal(reason)), cancellationToken);
        throw new PluginInstallFailedException(reason, isOci
            ? "OCI registry host is not on the allowlist."
            : "Asset download URL host is not on the provider allowlist.");
    }

    private async Task RefuseEntryAssetAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var entryAssetName = attempt.EntryAssetName;
        var entryAssetRegex = attempt.IsWasm ? PluginReleaseManifest.ModuleAssetNameRegex : PluginReleaseManifest.DllAssetNameRegex;
        if (!string.IsNullOrEmpty(entryAssetName) && entryAssetRegex.IsMatch(entryAssetName))
            return;

        var reason = "invalid_asset_name";
        await auditWriter.WriteAsync(attempt.Failed(attempt.Refusal(reason)), cancellationToken);
        throw new PluginInstallFailedException(reason, $"entry asset name '{entryAssetName}' does not match the required pattern for loader '{attempt.Manifest.Loader}'.");
    }

    private async Task RefusePluginTypeIdAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        foreach (var (applies, reason, problem) in PluginTypeIdRules)
        {
            if (!applies(manifest))
                continue;

            await auditWriter.WriteAsync(
                attempt.Failed(new { repo.Slug, release.Version, reason, manifest.PluginTypeId }),
                cancellationToken);
            throw new PluginInstallFailedException(reason, problem(manifest.PluginTypeId));
        }
    }

    private async Task RefuseHostRuntimeAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        if (PluginReleaseManifest.HostRefusal(release.ManifestJson, manifest.PluginTypeId, release.Version, hostRuntime,
                unattended: attempt.IsAutoUpdate) is not { } hostRefusal)
            return;

        await auditWriter.WriteAsync(
            attempt.Failed(new { repo.Slug, release.Version, reason = hostRefusal.Reason, manifest.PluginTypeId, detail = hostRefusal.Detail }),
            cancellationToken);
        throw new PluginInstallFailedException(hostRefusal.Reason, hostRefusal.Detail);
    }

    private async Task ResolveInstancesAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var (repo, release, manifest, request) = (attempt.Repo, attempt.Release, attempt.Manifest, attempt.Request);
        var requestedTargetInstance = request.InstanceId is { } requestedInstanceId
            ? await db.PluginInstances.FirstOrDefaultAsync(p => p.Id == requestedInstanceId, cancellationToken)
            : null;
        if (request.InstanceId is not null && (requestedTargetInstance is null
            || requestedTargetInstance.PluginTypeId != manifest.PluginTypeId))
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { repo.Slug, release.Version, reason = "instance_not_found", requestedInstanceId = request.InstanceId }),
                cancellationToken);
            throw new PluginInstallFailedException("instance_not_found", "The requested plugin instance does not belong to this plugin type.");
        }

        if (requestedTargetInstance is { IsDeleting: true })
            throw new PluginInstanceDeletingException(requestedTargetInstance.Id);

        attempt.TypeInstances = await db.PluginInstances.AsNoTracking()
            .Where(p => p.PluginTypeId == manifest.PluginTypeId)
            .OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Id).ToListAsync(cancellationToken);
        if (request.InstanceId is null && attempt.TypeInstances.Count > 0)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { repo.Slug, release.Version, reason = PluginInstallFailedException.InstanceNotNamedReason, existingInstanceIds = attempt.TypeInstances.Select(p => p.Id).ToArray() }),
                cancellationToken);
            throw new PluginInstallFailedException(PluginInstallFailedException.InstanceNotNamedReason,
                $"The plugin type '{manifest.PluginTypeId}' is already installed with instances. Installing it again updates one of them, "
                + "so the request has to name that instance (instanceId); a new instance of an installed type is created through create-instance.");
        }

        attempt.TargetInstance = requestedTargetInstance;
        if (requestedTargetInstance is not null)
            await RefuseInvalidConfigHostsAsync(attempt, cancellationToken);
    }

    private async Task RefuseInvalidConfigHostsAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        try { PluginConfigHosts.RefuseInvalidOwnerValues(attempt.Manifest.Permissions.Hosts, attempt.Request.Config); }
        catch (PluginConfigFieldInvalidException ex)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { attempt.Repo.Slug, attempt.Release.Version, reason = "plugin_config_field_invalid", fields = ex.InvalidFields }),
                cancellationToken);
            throw;
        }
    }

    private async Task ResolveWorkloadsAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var (release, manifest) = (attempt.Release, attempt.Manifest);
        var hasDeployment = manifest.Deployment is not null;
        if (hasDeployment && attempt.TargetInstance is { } targetInstance)
        {
            attempt.TargetWorkloadRows = await workloadInstanceRepository.ListByPluginInstanceAsync(targetInstance.Id, cancellationToken);
            attempt.WorkloadRowsByInstance[targetInstance.Id] = attempt.TargetWorkloadRows;
        }

        var baseline = WorkloadDeploymentConsent.ResolveUpdateBaseline(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken), manifest.PluginTypeId);
        var cheaplyEligible = WorkloadDeploymentConsent.ShouldInterceptForWorkloadUpdate(
            baseline.PreviousVersion, isUpdate: baseline.IsUpdate, release.Version, hasDeployment,
            workloadInstanceCount: 1);
        var workloadInstanceCount = cheaplyEligible ? await CountTypeWorkloadsAsync(attempt, cancellationToken) : 0;
        attempt.InterceptForWorkloadUpdate = WorkloadDeploymentConsent.ShouldInterceptForWorkloadUpdate(
            baseline.PreviousVersion, isUpdate: baseline.IsUpdate, release.Version, hasDeployment,
            workloadInstanceCount);

        if (manifest.Deployment is { } reseedDeployment && attempt.Request.DeploymentParameters is { } submittedParameters)
        {
            attempt.Request = attempt.Request with
            {
                DeploymentParameters = await workloadGates.ReseedOmittedReservedParametersAsync(
                    reseedDeployment, attempt.TargetInstance, submittedParameters, attempt.TargetWorkloadRows, cancellationToken),
            };
        }
    }

    private async Task<int> CountTypeWorkloadsAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var workloadInstanceCount = 0;
        foreach (var typeInstance in attempt.TypeInstances.Where(instance => !instance.IsDeleting))
        {
            if (!attempt.WorkloadRowsByInstance.TryGetValue(typeInstance.Id, out var workloads))
            {
                workloads = await workloadInstanceRepository.ListByPluginInstanceAsync(typeInstance.Id, cancellationToken);
                attempt.WorkloadRowsByInstance[typeInstance.Id] = workloads;
            }
            workloadInstanceCount += workloads.Count;
            if (workloads.Count > 0)
                attempt.InstancesWithWorkloads.Add(typeInstance);
        }

        return workloadInstanceCount;
    }

    private async Task JudgeSecretBindingsAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        if (attempt.Manifest.Deployment is not { } secretDeployment)
            return;

        var decidesFromSibling = attempt.InterceptForWorkloadUpdate && !attempt.TargetHasWorkloads;
        var secretParameters = decidesFromSibling
            ? WorkloadDeploymentParameters.EmptyDeploymentParameters
            : attempt.Request.DeploymentParameters ?? WorkloadDeploymentParameters.EmptyDeploymentParameters;
        var decisionRows = decidesFromSibling ? SiblingDecisionRows(attempt) : attempt.TargetWorkloadRows;
        var priorParameters = decisionRows.Count == 0
            ? new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal)
            : WorkloadDeploymentParameters.PriorParametersByWorkload(decisionRows.Select(row =>
                (row.WorkloadId, row.GetResolvedParameters())));
        var ambiguousKeys = WorkloadDeploymentParameters.AmbiguousExistingClaimKeys(secretDeployment);
        var workloadCandidates = WorkloadSecretBindingPolicy.BuildCandidates(
            secretDeployment.Workloads, priorParameters, secretParameters, workloadParameterSecretCodec, ambiguousKeys);
        attempt.WorkloadCandidates = workloadCandidates;
        attempt.WorkloadBindingChanges = WorkloadSecretBindingPolicy.Changes(secretDeployment.Workloads, workloadCandidates).ToArray();
        if (attempt.WorkloadBindingChanges.Length > 0)
        {
            if (attempt.IsAutoUpdate)
                throw new PluginInstallFailedException(
                    "secret_binding_requires_operator",
                    "This release changes which secrets the plugin's workloads are bound to. An automatic update never "
                    + "binds a secret; install the version by hand, as a holder of secrets.bind.");
            await authorizationService.EnsurePermissionAsync(attempt.ActorUserId, PermissionCodes.SecretsBind, cancellationToken);
        }

        ValidateSecretReferences(secretDeployment, workloadCandidates);
    }

    private static IReadOnlyList<WorkloadInstance> SiblingDecisionRows(PluginInstallAttempt attempt)
    {
        var decisionInstance = attempt.InstancesWithWorkloads.FirstOrDefault();
        return decisionInstance is not null && attempt.WorkloadRowsByInstance.TryGetValue(decisionInstance.Id, out var fallbackRows)
            ? fallbackRows
            : [];
    }

    private void ValidateSecretReferences(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest secretDeployment,
        IReadOnlyDictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters> workloadCandidates)
    {
        foreach (var workload in secretDeployment.Workloads)
            WorkloadSecretBindingPolicy.ValidateReferences([workload], workloadCandidates[workload.Id].Candidate,
                secretProviderRegistry, workloadParameterSecretCodec);
        if (secretReferenceOptions?.CurrentValue.RequireReferences != true || secretProviderRegistry.Providers.Count == 0)
            return;
        foreach (var workload in secretDeployment.Workloads)
            RequireSecretReferencesPolicy.ValidateWorkloadParameters([workload], workloadCandidates[workload.Id].Candidate,
                workloadCandidates[workload.Id].Prior, true, secretProviderRegistry);
    }

    private async Task JudgeConsentAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var (repo, release, manifest) = (attempt.Repo, attempt.Release, attempt.Manifest);
        attempt.EffectiveParameters = WorkloadDeploymentParameters.EffectiveParametersByWorkload(attempt.WorkloadCandidates);
        var approvalProvider = await workloadGates.ResolveConsentProviderAsync(manifest.PluginTypeId, cancellationToken);
        try
        {
            (attempt.DeploymentRequiresApproval, attempt.CandidateConsent) = WorkloadDeploymentConsent.JudgeConsentCandidate(
                manifest.Deployment, attempt.EffectiveParameters, attempt.Request.DeploymentParameters,
                workloadGates.DescribeProvider(approvalProvider), attempt.IsAutoUpdate);
        }
        catch (Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolutionException ex)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { repo.Slug, release.Version, reason = PluginRepositoryService.WorkloadParameterValueInvalidReason, parameter = ex.ParameterName }),
                cancellationToken);
            throw new PluginInstallFailedException(PluginRepositoryService.WorkloadParameterValueInvalidReason, ex.Message, ex);
        }
        catch (Exception ex)
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { repo.Slug, release.Version, reason = "workload_privilege_determination_failed" }),
                cancellationToken);
            throw new PluginInstallFailedException(
                "workload_privilege_determination_failed",
                "Could not determine the deployment's privilege level; refusing the install fail-closed.", ex);
        }
    }

    private async Task EnforceApprovalGateAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        if (!attempt.DeploymentRequiresApproval || attempt.IsAutoUpdate)
            return;

        var (repo, release, manifest, request) = (attempt.Repo, attempt.Release, attempt.Manifest, attempt.Request);
        var permissionCodes = await authorizationService.GetPermissionCodesAsync(attempt.ActorUserId, cancellationToken);
        var callerHoldsApprove = permissionCodes.Contains(PermissionCodes.WorkloadsApprove, StringComparer.OrdinalIgnoreCase);

        var consentCoveredByPriorInstall = await workloadGates.IsConsentCoveredByPriorInstallAsync(
            repo.Id, manifest, attempt.CandidateConsent, cancellationToken);

        if (attempt.Caller == CapabilityCaller.Actor
            && !capabilities.IsOn(CapabilitySwitches.PrivilegedInstall)
            && !consentCoveredByPriorInstall && attempt.CandidateConsent is not null
            && PrivilegedWideningJudge.Widens(attempt.CandidateConsent))
        {
            capabilities.Ensure(CapabilitySwitches.PrivilegedInstall, attempt.Caller, "Consenting to a privileged workload install is refused.");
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
                    attempt.ReleaseEntry("plugin.install.forbidden",
                        new { repo.Slug, release.Version, manifest.PluginTypeId, reason = "workloads_approve_required" }),
                    cancellationToken);
                await authorizationService.EnsurePermissionAsync(attempt.ActorUserId, PermissionCodes.WorkloadsApprove, cancellationToken);
                break;

            case WorkloadApprovalGateResult.MissingAcknowledgement:
                await auditWriter.WriteAsync(
                    attempt.ReleaseEntry("plugin.install.forbidden",
                        new { repo.Slug, release.Version, manifest.PluginTypeId, reason = "workload_consent_required" }),
                    cancellationToken);
                throw new PluginInstallFailedException(
                    "workload_consent_required",
                    "This deployment requests host privileges; you must acknowledge the deployment consent panel before installing.");

            default:
                if (!request.WorkloadConsentAcknowledged && consentCoveredByPriorInstall)
                {
                    await auditWriter.WriteAsync(
                        attempt.ReleaseEntry("plugin.install.consent_covered",
                            new { repo.Slug, release.Version, manifest.PluginTypeId, reason = "covered_by_recorded_consent" }),
                        cancellationToken);
                }
                break;
        }
    }

    private async Task DeriveGrantAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var (repo, release, manifest, request) = (attempt.Repo, attempt.Release, attempt.Manifest, attempt.Request);
        (attempt.GrantedCodes, attempt.GrantedDeviceTypes, attempt.GrantedHosts) = PluginReleaseManifest.DeriveEffectiveGrant(
            manifest.Permissions, request.GrantedPermissions, request.GrantedDeviceTypes, request.GrantedHosts);

        if (attempt.IsAutoUpdate)
            return;

        var missingRequired = PluginReleaseManifest.MissingRequiredCodes(manifest.Permissions, attempt.GrantedCodes);
        if (missingRequired.Count == 0)
            return;

        await auditWriter.WriteAsync(
            attempt.ReleaseEntry("plugin.install.forbidden",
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

    private async Task ResolveTargetPathAsync(PluginInstallAttempt attempt, CancellationToken cancellationToken)
    {
        var (repo, release) = (attempt.Repo, attempt.Release);
        var targetDir = Path.Combine(PluginInstalledArtifacts.ResolveInstallRoot(options), repo.Id.ToString("D"), release.Version);
        attempt.TargetDir = targetDir;
        attempt.TargetPath = targetDir;
        if (attempt.IsList)
            return;

        if (!signatureRevalidation.TryEntryPathIn(release.ManifestJson, targetDir, attempt.EntryAssetName, out var targetPath))
        {
            await auditWriter.WriteAsync(
                attempt.Failed(new { repo.Slug, release.Version, reason = PluginRepositoryService.InvalidManifestCode }),
                cancellationToken);
            throw new PluginInstallFailedException(PluginRepositoryService.InvalidManifestCode, "The plugin manifest names no usable entry.");
        }

        attempt.TargetPath = targetPath;
        var fullTarget = Path.GetFullPath(targetPath);
        var fullDir = Path.GetFullPath(targetDir);
        if (fullTarget.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || fullTarget.StartsWith(fullDir + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            return;

        await auditWriter.WriteAsync(attempt.Failed(new { repo.Slug, release.Version, reason = "invalid_asset_name" }), cancellationToken);
        throw new PluginInstallFailedException("invalid_asset_name", "Resolved DLL path escapes the plugin install root.");
    }
}
