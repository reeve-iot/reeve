using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts.Applications;
using Reeve.Domain.Applications;
using Reeve.Domain.Permissions;
using Reeve.Domain.Workloads;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.Preview;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Domain.DesiredSpec;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Applications;

public sealed class ApplicationNotFoundException(string message) : Exception(message);

public sealed class ApplicationRefusedException(string code, string message) : Exception(message)
{
    public const string RequirementsChanged = "requirements_changed";

    public const string Invalid = "invalid";

    public const string Held = "held";

    public const string Busy = "busy";

    public string Code { get; } = code;
}

public interface IWorkloadApplicationService
{
    IReadOnlyList<ApplicationTypeDto> ListTypes();

    Task<IReadOnlyList<ApplicationDto>> ListAsync(CancellationToken cancellationToken);

    Task<ApplicationDto> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<ApplicationPreviewResponse> PreviewAsync(
        string typeId, ApplicationPreviewRequest request, CancellationToken cancellationToken);

    Task<ApplicationDto> DeployAsync(
        Guid actorUserId, string typeId, ApplicationDeployRequest request, CancellationToken cancellationToken);

    Task<ApplicationUpdatePreviewResponse> PreviewUpdateAsync(
        Guid id, ApplicationUpdatePreviewRequest request, CancellationToken cancellationToken);

    Task<ApplicationDto> UpdateAsync(
        Guid actorUserId, Guid id, ApplicationUpdateRequest request, CancellationToken cancellationToken);

    Task<ApplicationDto> SetEnabledAsync(Guid actorUserId, Guid id, bool enabled, CancellationToken cancellationToken);

    Task RemoveAsync(Guid actorUserId, Guid id, bool purgeData, CancellationToken cancellationToken);

    Task<ApplicationDto> DeployPluginPoolAsync(
        Guid actorUserId, Guid applicationId, ApplicationDeployRequest request, CancellationToken cancellationToken);

    Task<bool> RemovePluginPoolAsync(
        Guid actorUserId, Guid applicationId, Func<CancellationToken, Task> removeThePool, CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeTeardown = null);

    Task<PoolReplicaSupport> PluginPoolReplicaSupportAsync(Guid? applicationId, CancellationToken cancellationToken);

    Task SetPluginPoolReplicasAsync(
        Guid actorUserId, Guid applicationId, int replicas, Func<CancellationToken, Task> recordTheChange, CancellationToken cancellationToken);

    Task<PluginPoolsUpdatePreviewResponse?> PreviewPluginPoolsUpdateAsync(CancellationToken cancellationToken);

    Task<Guid?> UpdatePluginPoolsAsync(
        Guid actorUserId, IReadOnlyDictionary<Guid, string> fingerprints, CancellationToken cancellationToken);
}

public sealed partial class WorkloadApplicationService(
    ReeveDbContext db,
    IApplicationTypeCatalog catalog,
    IWorkloadInstallPreviewService preview,
    IWorkloadRequirementsService requirements,
    IWorkloadLifecycleService lifecycle,
    IWorkloadUpdateInitiator updates,
    IActiveWorkloadIntentProvider activeIntents,
    IWorkloadUpdateIntentRepository intents,
    IWorkloadInstanceRepository workloadInstances,
    IWorkloadGroupRepository groups,
    IWorkloadProviderSwitchGate switchGate,
    IWorkloadOrchestratorSettingsService orchestratorSettings,
    IWorkloadProviderRegistry providers,
    IAttachmentPinBuilder attachmentPins,
    IApplicationConsentEnforcer enforcer,
    IClusterMutexProvider mutexes,
    IHostBuildConsensus hostBuilds,
    IAuthorizationService authorization,
    IDeploymentCapabilities capabilities,
    IAuditWriter auditWriter,
    ISystemClock clock,
    ILogger<WorkloadApplicationService> logger) : IWorkloadApplicationService
{
    private static readonly IReadOnlyDictionary<string, string?> NoValues =
        new Dictionary<string, string?>(StringComparer.Ordinal);

    public IReadOnlyList<ApplicationTypeDto> ListTypes()
        => [.. catalog.Types.Select(type => new ApplicationTypeDto
        {
            TypeId = type.TypeId,
            DisplayName = type.DisplayName,
            Version = type.Version,
            Singleton = type.Singleton,
            DeploymentJson = type.DeploymentJson,
        })];

    public async Task<IReadOnlyList<ApplicationDto>> ListAsync(CancellationToken cancellationToken)
    {
        var applications = await db.WorkloadApplications.AsNoTracking()
            .OrderBy(application => application.CreatedAtUtc).ThenBy(application => application.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var typeIds = applications.Select(application => application.TypeId).Distinct(StringComparer.Ordinal).ToList();
        var versions = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var typeId in typeIds)
        {
            versions[typeId] = (await groups.GetAsync(typeId, cancellationToken).ConfigureAwait(false))?.InstalledVersion;
        }

        var releases = await db.WorkloadApplicationReleases.AsNoTracking()
            .Where(release => typeIds.Contains(release.TypeId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<ApplicationDto>(applications.Count);
        foreach (var application in applications)
        {
            var version = versions[application.TypeId];
            var release = releases.FirstOrDefault(candidate =>
                candidate.TypeId == application.TypeId && candidate.Version == version);
            result.Add(await ToDtoAsync(application, version, release?.DeploymentJson, cancellationToken).ConfigureAwait(false));
        }

        return result;
    }

    public async Task<ApplicationDto> GetAsync(Guid id, CancellationToken cancellationToken)
        => await ToDtoAsync(await FindAsync(id, tracked: false, cancellationToken).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);

    public async Task<ApplicationPreviewResponse> PreviewAsync(
        string typeId, ApplicationPreviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var type = RequireType(typeId);
        var parameters = request.Parameters ?? NoValues;
        RefuseInvalidParameters(type, parameters);
        var provider = request.Provider
            ?? (await orchestratorSettings.GetAsync(cancellationToken).ConfigureAwait(false)).EffectiveProvider;
        var consent = await preview.GetDeploymentConsentPreviewAsync(
                type.Deployment, type.TypeId, type.Version, parameters, provider, cancellationToken)
            .ConfigureAwait(false);
        if (!consent.Ok)
        {
            return new ApplicationPreviewResponse { Consent = consent };
        }

        var read = await ReadInstallAsync(type, parameters, cancellationToken).ConfigureAwait(false);
        return new ApplicationPreviewResponse
        {
            Consent = consent,
            RequirementsFingerprint = read.Fingerprint,
            RequiresPrivilegedInstall = read.After.Values.Any(PrivilegedWideningJudge.Widens),
        };
    }

    private static void RefuseInvalidParameters(ApplicationType type, IReadOnlyDictionary<string, string?> parameters)
    {
        if (ApplicationParameterRules.Refusal(type.TypeId, parameters) is { } refusal)
        {
            throw new ApplicationRefusedException(ApplicationRefusedException.Invalid, refusal);
        }
    }

    public const string PoolDeployedByPoolsText =
        "A plugin pool is deployed and removed in Settings > Plugins > Pools, which creates and deletes its pool with it.";

    public const string PoolsUpdatedTogetherText =
        "The plugin pools are updated together in Settings > Plugins > Pools, where Reeve brings every pool to the manifest of its own build.";

    public Task<ApplicationDto> DeployAsync(
        Guid actorUserId, string typeId, ApplicationDeployRequest request, CancellationToken cancellationToken)
    {
        var type = RequireType(typeId);
        if (string.Equals(type.TypeId, PluginPoolApplication.TypeId, StringComparison.Ordinal))
        {
            throw new ApplicationRefusedException(ApplicationRefusedException.Invalid, PoolDeployedByPoolsText);
        }

        return DeployAsync(actorUserId, type, Guid.NewGuid(), request, cancellationToken);
    }

    public Task<ApplicationDto> DeployPluginPoolAsync(
        Guid actorUserId, Guid applicationId, ApplicationDeployRequest request, CancellationToken cancellationToken)
        => DeployAsync(actorUserId, RequireType(PluginPoolApplication.TypeId), applicationId, request, cancellationToken);

    private async Task<ApplicationDto> DeployAsync(
        Guid actorUserId, ApplicationType type, Guid id, ApplicationDeployRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await authorization.EnsurePermissionAsync(actorUserId, PermissionCodes.WorkloadsApprove, cancellationToken)
            .ConfigureAwait(false);
        await using var admission = type.Singleton
            ? await AdmitSingletonAsync(type, cancellationToken).ConfigureAwait(false)
            : await AdmitChangeAsync(id, cancellationToken).ConfigureAwait(false);
        await RefuseASecondSingletonAsync(type, cancellationToken).ConfigureAwait(false);
        await RefuseADeletedPoolAsync(type, id, cancellationToken).ConfigureAwait(false);
        await RefuseWhileARemovedApplicationIsTornDownAsync(type, cancellationToken).ConfigureAwait(false);

        if (await switchGate.ReadAsync(cancellationToken).ConfigureAwait(false) is { } pending)
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Held,
                $"A switch to the workload provider '{pending.DeclaredTarget}' is pending; deploy the application after it.");
        }

        var parameters = request.Parameters ?? NoValues;
        RefuseInvalidParameters(type, parameters);
        var version = await InstallVersionAsync(type, cancellationToken).ConfigureAwait(false);
        var read = await ReadInstallAsync(type, parameters, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(request.RequirementsFingerprint, read.Fingerprint, StringComparison.Ordinal))
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.RequirementsChanged,
                "What the application requires changed since it was reviewed. Review it again.");
        }

        if (read.After.Values.Any(PrivilegedWideningJudge.Widens))
        {
            capabilities.Ensure(CapabilitySwitches.PrivilegedInstall, CapabilityCaller.Actor, "Deploying a privileged application is refused.");
        }

        var settings = await orchestratorSettings.GetAsync(cancellationToken).ConfigureAwait(false);
        var profile = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            type.Deployment, parameters, providers.Describe(settings.EffectiveProvider));
        var uncovered = WorkloadConsentEnforcer.Uncovered(read.After, profile);
        if (uncovered.Count > 0)
        {
            throw new InvalidOperationException(
                $"The consent derived for application type '{type.TypeId}' does not cover what it requires: {string.Join("; ", uncovered)}.");
        }

        var application = new WorkloadApplication(
            id,
            type.TypeId,
            string.IsNullOrWhiteSpace(request.DisplayName) ? type.DisplayName : request.DisplayName,
            profile,
            actorUserId,
            clock.UtcNow);
        RefuseIfLost(admission, LostBeforeDeployText);
        await RecordReleaseAsync(type, cancellationToken).ConfigureAwait(false);

        var pins = await attachmentPins.PinsAsync(
                WorkloadConsentEnforcer.ConsentedOperatorNetworkNames(read.After, profile), cancellationToken)
            .ConfigureAwait(false);
        RefuseIfLost(admission, LostBeforeDeployText);
        var materialized = await lifecycle.MaterializeAsync(
            new WorkloadGroupInstall
            {
                GroupInstanceId = id,
                GroupId = type.TypeId,
                SourceKey = ApplicationManifestSource.SourceKey,
                Version = version,
                Parameters = parameters,
                AttachmentPins = pins,
                RequirementsFingerprint = read.Fingerprint,
                SuppressReconcileNudge = true,
            },
            cancellationToken).ConfigureAwait(false);
        if (materialized.Outcome != WorkloadMaterializeOutcome.Materialized)
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Invalid,
                materialized.Message ?? $"The application could not be deployed ({materialized.Outcome}).");
        }

        await StoreParametersAsync(type, id, parameters, cancellationToken).ConfigureAwait(false);
        await RecordOwnerAsync(type, application, cancellationToken).ConfigureAwait(false);
        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "application.deployed", "WorkloadApplication", id, new
            {
                application.TypeId,
                Version = version,
                requirementsFingerprint = read.Fingerprint,
            }),
            cancellationToken).ConfigureAwait(false);
        LogDeployed(logger, id, type.TypeId, version);
        return await ToDtoAsync(application, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ApplicationUpdatePreviewResponse> PreviewUpdateAsync(
        Guid id, ApplicationUpdatePreviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await RefuseAPluginPoolAsync(id, cancellationToken).ConfigureAwait(false);
        var target = await RequireUpdateTargetAsync(id, tracked: false, cancellationToken).ConfigureAwait(false);
        RefuseInvalidParameters(target.Type, request.Parameters ?? NoValues);
        var consent = await preview.GetDeploymentConsentPreviewAsync(
                target.Type.Deployment, target.Type.TypeId, target.Type.Version,
                CandidateParameters(target.Rows, request.Parameters), target.Provider, cancellationToken)
            .ConfigureAwait(false);
        var response = new ApplicationUpdatePreviewResponse
        {
            FromVersion = target.FromVersion,
            ToVersion = target.Type.Version,
            DeploymentJson = target.Type.DeploymentJson,
            Consent = consent,
        };
        if (!consent.Ok)
        {
            return response;
        }

        var read = await ReadUpdateAsync(target, request.Parameters, cancellationToken).ConfigureAwait(false);
        return response with
        {
            RequirementsFingerprint = read.Fingerprint,
            RequiresPrivilegedInstall = WidensIntoPrivilege(read.After, target.Application.ConsentedProfile),
        };
    }

    public async Task<ApplicationDto> UpdateAsync(
        Guid actorUserId, Guid id, ApplicationUpdateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await authorization.EnsurePermissionAsync(actorUserId, PermissionCodes.WorkloadsApprove, cancellationToken)
            .ConfigureAwait(false);
        await RefuseAPluginPoolAsync(id, cancellationToken).ConfigureAwait(false);
        await using var admission = await AdmitChangeAsync(id, cancellationToken).ConfigureAwait(false);
        var target = await RequireUpdateTargetAsync(id, tracked: true, cancellationToken).ConfigureAwait(false);
        RefuseInvalidParameters(target.Type, request.Parameters ?? NoValues);
        if (!target.Application.IsEnabled)
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Invalid,
                "The application is stopped, and the workloads of a stopped application are held. Start it, then update it.");
        }

        if (await switchGate.ReadAsync(cancellationToken).ConfigureAwait(false) is { } pending)
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Held,
                $"A switch to the workload provider '{pending.DeclaredTarget}' is pending; update the application after it.");
        }

        var read = await ReadUpdateAsync(target, request.Parameters, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(request.RequirementsFingerprint, read.Fingerprint, StringComparison.Ordinal))
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.RequirementsChanged,
                "What the update requires changed since it was reviewed. Review it again.");
        }

        var recorded = target.Application.ConsentedProfile;
        if (WidensIntoPrivilege(read.After, recorded))
        {
            capabilities.Ensure(CapabilitySwitches.PrivilegedInstall, CapabilityCaller.Actor, "Updating the application to a privileged deployment is refused.");
        }

        var profile = JoinedConsent(target, recorded, read.After, request.Parameters);
        RefuseIfLost(admission);
        await RecordReleaseAsync(target.Type, cancellationToken).ConfigureAwait(false);
        RefuseIfLost(admission);
        target.Application.RecordConsent(profile, clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var existing = target.Rows.Select(row => row.WorkloadId).ToHashSet(StringComparer.Ordinal);
        var pins = await attachmentPins.PinsAsync(
                WorkloadConsentEnforcer.ConsentedOperatorNetworkNames(read.After, profile)
                    .Where(entry => existing.Contains(entry.Key))
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal),
                cancellationToken)
            .ConfigureAwait(false);
        WorkloadUpdateInitiationResult initiation;
        try
        {
            RefuseIfLost(
                admission,
                "This replica lost its hold on the application before it started the update, so no update was started. The consent the update needs stays recorded. Try again.");
            initiation = await updates.InitiateAsync(
            new WorkloadUpdateInitiationRequest
            {
                PluginInstanceId = id,
                CandidateVersion = target.Type.Version,
                Precondition = new WorkloadWritePrecondition
                {
                    RequirementsFingerprint = read.Fingerprint,
                    AttachmentPins = pins,
                },
                ActorUserId = actorUserId,
                OperatorParameters = request.Parameters,
            },
            cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await SettleConsentAsync(admission, id, profile, recorded, onlyWithoutUpdate: true).ConfigureAwait(false);
            throw;
        }

        if (initiation.Outcome != WorkloadUpdateInitiationOutcome.Started)
        {
            await SettleConsentAsync(admission, id, profile, recorded, onlyWithoutUpdate: false).ConfigureAwait(false);
        }

        switch (initiation.Outcome)
        {
            case WorkloadUpdateInitiationOutcome.Started:
                break;
            case WorkloadUpdateInitiationOutcome.AlreadyInProgress:
                throw new ApplicationRefusedException(
                    ApplicationRefusedException.Busy,
                    "An update of the application is running. Wait for it to finish, or abandon it, before starting another.");
            case WorkloadUpdateInitiationOutcome.PreconditionFailed:
                throw new ApplicationRefusedException(
                    ApplicationRefusedException.RequirementsChanged,
                    initiation.RefusalMessage ?? "What the update requires changed since it was reviewed. Review it again.");
            default:
                throw new ApplicationRefusedException(
                    ApplicationRefusedException.Invalid,
                    initiation.RefusalMessage ?? $"The application could not be updated ({initiation.Outcome}).");
        }

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "application.update_started", "WorkloadApplication", id, new
            {
                target.Application.TypeId,
                target.FromVersion,
                ToVersion = target.Type.Version,
                initiation.IntentId,
                requirementsFingerprint = read.Fingerprint,
            }),
            cancellationToken).ConfigureAwait(false);
        LogUpdateStarted(logger, id, target.Type.TypeId, target.FromVersion, target.Type.Version);
        return await ToDtoAsync(target.Application, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PoolReplicaSupport> PluginPoolReplicaSupportAsync(Guid? applicationId, CancellationToken cancellationToken)
    {
        var bound = applicationId is { } id
            ? (await workloadInstances.ListByPluginInstanceAsync(id, cancellationToken).ConfigureAwait(false))
                .Select(row => row.Provider)
                .FirstOrDefault(provider => provider is not null)
            : null;
        var effective = bound ?? (await orchestratorSettings.GetAsync(cancellationToken).ConfigureAwait(false)).EffectiveProvider;
        var descriptor = providers.Describe(effective);
        var name = descriptor.DisplayName ?? descriptor.Id.ToString();
        return descriptor.Offers(WorkloadFeature.Replicas)
            ? new PoolReplicaSupport.Offered(name)
            : new PoolReplicaSupport.NotOffered(name);
    }

    public async Task SetPluginPoolReplicasAsync(
        Guid actorUserId, Guid applicationId, int replicas, Func<CancellationToken, Task> recordTheChange, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recordTheChange);
        await authorization.EnsurePermissionAsync(actorUserId, PermissionCodes.WorkloadsApprove, cancellationToken)
            .ConfigureAwait(false);
        await using var admission = await AdmitChangeAsync(applicationId, cancellationToken).ConfigureAwait(false);
        if (await activeIntents.GetActiveIntentIdAsync(applicationId, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Busy,
                "The pool is being updated. Change its replica count once the update ends.");
        }

        RefuseIfLost(admission);
        foreach (var row in await workloadInstances.ListByPluginInstanceAsync(applicationId, cancellationToken).ConfigureAwait(false))
        {
            await lifecycle.SetParametersAsync(
                    row.Id, PluginPoolApplication.WithReplicas(row.GetResolvedParameters(), replicas)!, cancellationToken)
                .ConfigureAwait(false);
            RefuseIfLost(admission, LostAfterPoolReplicasWritten);
        }

        await recordTheChange(cancellationToken).ConfigureAwait(false);
    }

    public async Task<PluginPoolsUpdatePreviewResponse?> PreviewPluginPoolsUpdateAsync(CancellationToken cancellationToken)
    {
        var update = await PoolsUpdateAsync(tracked: false, cancellationToken).ConfigureAwait(false);
        if (update is null)
        {
            return null;
        }

        var names = await PoolNamesAsync(cancellationToken).ConfigureAwait(false);
        var pools = new List<PluginPoolUpdatePreview>(update.Targets.Count);
        foreach (var target in update.Targets)
        {
            pools.Add(await PreviewPoolAsync(target, names, cancellationToken).ConfigureAwait(false));
        }

        return new PluginPoolsUpdatePreviewResponse
        {
            FromVersion = update.FromVersion,
            ToVersion = update.Type.Version,
            DeploymentJson = update.Type.DeploymentJson,
            Automatic = pools.All(pool => pool.Enabled
                && !pool.LastUpdateFailed
                && pool.Consent.Ok
                && pool.RequirementsFingerprint is not null
                && !pool.WidensConsent
                && !pool.RequiresPrivilegedInstall),
            Pools = pools,
        };
    }

    public async Task<Guid?> UpdatePluginPoolsAsync(
        Guid actorUserId, IReadOnlyDictionary<Guid, string> fingerprints, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fingerprints);
        await authorization.EnsurePermissionAsync(actorUserId, PermissionCodes.WorkloadsApprove, cancellationToken)
            .ConfigureAwait(false);
        var admissions = new Dictionary<Guid, IClusterMutex>();
        try
        {
            foreach (var id in fingerprints.Keys.Order())
            {
                admissions[id] = await AdmitChangeAsync(id, cancellationToken).ConfigureAwait(false);
            }

            return await UpdateAdmittedPoolsAsync(actorUserId, fingerprints, admissions, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (var admission in admissions.Values)
            {
                await admission.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<Guid?> UpdateAdmittedPoolsAsync(
        Guid actorUserId,
        IReadOnlyDictionary<Guid, string> fingerprints,
        IReadOnlyDictionary<Guid, IClusterMutex> admissions,
        CancellationToken cancellationToken)
    {
        var update = await PoolsUpdateAsync(tracked: true, cancellationToken).ConfigureAwait(false)
            ?? throw new ApplicationRefusedException(
                ApplicationRefusedException.Invalid,
                "The plugin pools run the manifest this build of Reeve has already; there is nothing to update.");
        if (!update.Targets.Select(target => target.Application.Id).ToHashSet().SetEquals(fingerprints.Keys))
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.RequirementsChanged,
                "The plugin pools changed since the update was reviewed. Review it again.");
        }

        var names = await PoolNamesAsync(cancellationToken).ConfigureAwait(false);
        if (update.Targets.FirstOrDefault(target => !target.Application.IsEnabled) is { } stopped)
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Invalid,
                $"The pool {PoolLabel(stopped.Application, names)} is stopped, and the workloads of a stopped pool are held, so no pool was updated. Start it or delete it, then update the pools.");
        }

        if (await switchGate.ReadAsync(cancellationToken).ConfigureAwait(false) is { } pending)
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Held,
                $"A switch to the workload provider '{pending.DeclaredTarget}' is pending; update the pools after it.");
        }

        var reads = new List<(UpdateTarget Target, WorkloadRequirementsRead Read)>(update.Targets.Count);
        foreach (var target in update.Targets)
        {
            var read = await ReadUpdateAsync(target, null, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(fingerprints[target.Application.Id], read.Fingerprint, StringComparison.Ordinal))
            {
                throw new ApplicationRefusedException(
                    ApplicationRefusedException.RequirementsChanged,
                    $"What the update of the pool {PoolLabel(target.Application, names)} requires changed since it was reviewed. Review it again.");
            }

            reads.Add((target, read));
        }

        if (reads.Any(entry => WidensIntoPrivilege(entry.Read.After, entry.Target.Application.ConsentedProfile)))
        {
            capabilities.Ensure(CapabilitySwitches.PrivilegedInstall, CapabilityCaller.Actor, "Updating the plugin pools to a privileged deployment is refused.");
        }

        var written = reads
            .Select(entry => (
                entry.Target,
                entry.Read,
                Prior: entry.Target.Application.ConsentedProfile,
                Profile: JoinedConsent(entry.Target, entry.Target.Application.ConsentedProfile, entry.Read.After, null)))
            .ToList();
        RefuseIfAnyLost(admissions.Values);
        await RecordReleaseAsync(update.Type, cancellationToken).ConfigureAwait(false);
        RefuseIfAnyLost(admissions.Values);
        foreach (var entry in written)
        {
            entry.Target.Application.RecordConsent(entry.Profile, clock.UtcNow);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var members = new List<WorkloadUpdateCohortMember>(written.Count);
        foreach (var entry in written)
        {
            var existing = entry.Target.Rows.Select(row => row.WorkloadId).ToHashSet(StringComparer.Ordinal);
            var pins = await attachmentPins.PinsAsync(
                    WorkloadConsentEnforcer.ConsentedOperatorNetworkNames(entry.Read.After, entry.Profile)
                        .Where(pair => existing.Contains(pair.Key))
                        .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                    cancellationToken)
                .ConfigureAwait(false);
            members.Add(new WorkloadUpdateCohortMember
            {
                GroupInstanceId = entry.Target.Application.Id,
                Precondition = new WorkloadWritePrecondition
                {
                    RequirementsFingerprint = entry.Read.Fingerprint,
                    AttachmentPins = pins,
                },
            });
        }

        var cohorts = updates as IWorkloadUpdateCohortInitiator
            ?? throw new InvalidOperationException("The workload update initiator cannot start an update cohort.");
        WorkloadUpdateCohortInitiationResult initiation;
        try
        {
            RefuseIfAnyLost(
                admissions.Values,
                "This replica lost its hold on a pool before it started the update, so no update was started. The consent the update needs stays recorded. Try again.");
            initiation = await cohorts.InitiateCohortAsync(
                new WorkloadUpdateCohortInitiationRequest
                {
                    CandidateVersion = update.Type.Version,
                    Members = members,
                    ActorUserId = actorUserId,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            foreach (var entry in written)
            {
                await SettleConsentAsync(
                        admissions[entry.Target.Application.Id], entry.Target.Application.Id, entry.Profile, entry.Prior, onlyWithoutUpdate: true)
                    .ConfigureAwait(false);
            }

            throw;
        }

        if (initiation.Outcome != WorkloadUpdateInitiationOutcome.Started)
        {
            foreach (var entry in written)
            {
                await SettleConsentAsync(
                        admissions[entry.Target.Application.Id], entry.Target.Application.Id, entry.Profile, entry.Prior, onlyWithoutUpdate: false)
                    .ConfigureAwait(false);
            }
        }

        switch (initiation.Outcome)
        {
            case WorkloadUpdateInitiationOutcome.Started:
                break;
            case WorkloadUpdateInitiationOutcome.AlreadyInProgress:
                throw new ApplicationRefusedException(
                    ApplicationRefusedException.Busy,
                    "An update of the plugin pools is running. Wait for it to finish, or abandon it, before starting another.");
            case WorkloadUpdateInitiationOutcome.PreconditionFailed:
                throw new ApplicationRefusedException(
                    ApplicationRefusedException.RequirementsChanged,
                    initiation.RefusalMessage ?? "What the update of the plugin pools requires changed since it was reviewed. Review it again.");
            default:
                throw new ApplicationRefusedException(
                    ApplicationRefusedException.Invalid,
                    initiation.RefusalMessage ?? $"The plugin pools could not be updated ({initiation.Outcome}).");
        }

        foreach (var entry in written)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "application.update_started", "WorkloadApplication", entry.Target.Application.Id, new
                {
                    entry.Target.Application.TypeId,
                    update.FromVersion,
                    ToVersion = update.Type.Version,
                    initiation.CohortId,
                    IntentId = initiation.Members
                        .FirstOrDefault(member => member.GroupInstanceId == entry.Target.Application.Id)?.IntentId,
                    requirementsFingerprint = entry.Read.Fingerprint,
                }),
                cancellationToken).ConfigureAwait(false);
        }

        LogPoolsUpdateStarted(logger, written.Count, update.FromVersion, update.Type.Version, initiation.CohortId);
        return initiation.CohortId;
    }

    private sealed record PoolsUpdate(ApplicationType Type, string FromVersion, IReadOnlyList<UpdateTarget> Targets);

    private async Task<PoolsUpdate?> PoolsUpdateAsync(bool tracked, CancellationToken cancellationToken)
    {
        var type = RequireType(PluginPoolApplication.TypeId);
        var query = tracked ? db.WorkloadApplications : db.WorkloadApplications.AsNoTracking();
        var applications = await query
            .Where(application => application.TypeId == type.TypeId)
            .OrderBy(application => application.CreatedAtUtc).ThenBy(application => application.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (applications.Count == 0)
        {
            return null;
        }

        var fromVersion = (await groups.GetAsync(type.TypeId, cancellationToken).ConfigureAwait(false))?.InstalledVersion;
        if (fromVersion is null || !await LagsAsync(type, fromVersion, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await RefuseSplitBuildsAsync(cancellationToken).ConfigureAwait(false);
        var targets = new List<UpdateTarget>(applications.Count);
        foreach (var application in applications)
        {
            targets.Add(await TargetOfAsync(application, type, fromVersion, cancellationToken).ConfigureAwait(false));
        }

        return new PoolsUpdate(type, fromVersion, targets);
    }

    private async Task<PluginPoolUpdatePreview> PreviewPoolAsync(
        UpdateTarget target, IReadOnlyDictionary<Guid, (string Id, string Name)> names, CancellationToken cancellationToken)
    {
        var consent = await preview.GetDeploymentConsentPreviewAsync(
                target.Type.Deployment, target.Type.TypeId, target.Type.Version,
                CandidateParameters(target.Rows, null), target.Provider, cancellationToken)
            .ConfigureAwait(false);
        var named = names.TryGetValue(target.Application.Id, out var pool) ? pool : ((string Id, string Name)?)null;
        var result = new PluginPoolUpdatePreview
        {
            ApplicationId = target.Application.Id,
            PoolId = named?.Id,
            PoolName = named?.Name,
            Enabled = target.Application.IsEnabled,
            LastUpdateFailed = await LastUpdateToFailedAsync(target.Application.Id, target.Type.Version, cancellationToken)
                .ConfigureAwait(false),
            Consent = consent,
        };
        if (!consent.Ok)
        {
            return result;
        }

        var read = await ReadUpdateAsync(target, null, cancellationToken).ConfigureAwait(false);
        return result with
        {
            RequirementsFingerprint = read.Fingerprint,
            WidensConsent = WidensConsent(read.After, target.Application.ConsentedProfile),
            RequiresPrivilegedInstall = WidensIntoPrivilege(read.After, target.Application.ConsentedProfile),
        };
    }

    private async Task<bool> LastUpdateToFailedAsync(Guid applicationId, string toVersion, CancellationToken cancellationToken)
        => await intents.GetLatestForInstanceAsync(applicationId, cancellationToken).ConfigureAwait(false) is
            { IsTerminal: true, Outcome: not WorkloadUpdateOutcome.Completed } latest
            && string.Equals(latest.ToVersion, toVersion, StringComparison.Ordinal);

    private async Task<IReadOnlyDictionary<Guid, (string Id, string Name)>> PoolNamesAsync(CancellationToken cancellationToken)
    {
        var rows = await db.PluginPools.AsNoTracking()
            .Where(pool => pool.ApplicationId != null)
            .Select(pool => new { ApplicationId = pool.ApplicationId!.Value, pool.Id, pool.Name })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.ToDictionary(row => row.ApplicationId, row => (row.Id, row.Name));
    }

    private static string PoolLabel(WorkloadApplication application, IReadOnlyDictionary<Guid, (string Id, string Name)> names)
        => names.TryGetValue(application.Id, out var pool) ? $"'{pool.Id}'" : $"of application {application.Id}";

    private async Task<bool> LagsAsync(ApplicationType type, string installedVersion, CancellationToken cancellationToken)
        => !string.Equals(installedVersion, type.Version, StringComparison.Ordinal)
            && !string.Equals(
                await RecordedDeploymentJsonAsync(type.TypeId, installedVersion, cancellationToken).ConfigureAwait(false),
                type.DeploymentJson,
                StringComparison.Ordinal);

    private async Task<string> InstallVersionAsync(ApplicationType type, CancellationToken cancellationToken)
    {
        if (type.Singleton
            || !await db.WorkloadApplications.AnyAsync(application => application.TypeId == type.TypeId, cancellationToken)
                .ConfigureAwait(false))
        {
            return type.Version;
        }

        var installed = (await groups.GetAsync(type.TypeId, cancellationToken).ConfigureAwait(false))?.InstalledVersion;
        if (installed is null || string.Equals(installed, type.Version, StringComparison.Ordinal))
        {
            return type.Version;
        }

        if (!await LagsAsync(type, installed, cancellationToken).ConfigureAwait(false))
        {
            return installed;
        }

        throw new ApplicationRefusedException(
            ApplicationRefusedException.Held,
            $"The deployed plugin pools run version {installed} of their manifest, and this build of Reeve has version {type.Version}. Reeve brings them to this build first, on its own or once their update is reviewed in Settings > Plugins > Pools; deploy this pool after that.");
    }

    private async Task RefuseAPluginPoolAsync(Guid id, CancellationToken cancellationToken)
    {
        var typeId = await db.WorkloadApplications.AsNoTracking()
            .Where(application => application.Id == id)
            .Select(application => application.TypeId)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (string.Equals(typeId, PluginPoolApplication.TypeId, StringComparison.Ordinal))
        {
            throw new ApplicationRefusedException(ApplicationRefusedException.Invalid, PoolsUpdatedTogetherText);
        }
    }

    private static void RefuseIfAnyLost(
        IEnumerable<IClusterMutex> admissions,
        string message = "This replica lost its hold on a pool before the change was written, so nothing was changed. Try again.")
    {
        foreach (var admission in admissions)
        {
            RefuseIfLost(admission, message);
        }
    }

    public async Task<ApplicationDto> SetEnabledAsync(
        Guid actorUserId, Guid id, bool enabled, CancellationToken cancellationToken)
    {
        await using var admission = await AdmitChangeAsync(id, cancellationToken).ConfigureAwait(false);
        var application = await FindAsync(id, tracked: true, cancellationToken).ConfigureAwait(false);
        await RefuseWhileUpdatingAsync(id, enabled ? "started" : "stopped", cancellationToken).ConfigureAwait(false);
        RefuseIfLost(admission);
        if (application.IsEnabled != enabled)
        {
            application.SetEnabled(enabled, clock.UtcNow);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, enabled ? "application.started" : "application.stopped", "WorkloadApplication", id, new
                {
                    application.TypeId,
                }),
                cancellationToken).ConfigureAwait(false);
        }

        await enforcer.EnforceAsync(application, cancellationToken).ConfigureAwait(false);
        return await ToDtoAsync(application, cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveAsync(Guid actorUserId, Guid id, bool purgeData, CancellationToken cancellationToken)
    {
        await using var admission = await AdmitChangeAsync(id, cancellationToken).ConfigureAwait(false);
        var application = await FindAsync(id, tracked: true, cancellationToken).ConfigureAwait(false);
        if (string.Equals(application.TypeId, PluginPoolApplication.TypeId, StringComparison.Ordinal))
        {
            throw new ApplicationRefusedException(ApplicationRefusedException.Invalid, PoolDeployedByPoolsText);
        }

        await RemoveAsync(actorUserId, admission, application, purgeData, cancellationToken).ConfigureAwait(false);
    }

    private const string LostBeforePoolRemoved = "This replica lost its hold on the pool's application before it removed the pool, so the pool was kept. Delete it again.";

    public async Task<bool> RemovePluginPoolAsync(
        Guid actorUserId, Guid applicationId, Func<CancellationToken, Task> removeThePool, CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeTeardown = null)
    {
        ArgumentNullException.ThrowIfNull(removeThePool);
        await using var admission = await AdmitChangeAsync(applicationId, cancellationToken).ConfigureAwait(false);
        var application = await db.WorkloadApplications
            .SingleOrDefaultAsync(candidate => candidate.Id == applicationId, cancellationToken).ConfigureAwait(false);
        if (application is not null)
        {
            await RemoveAsync(actorUserId, admission, application, purgeData: true, cancellationToken, beforeTeardown).ConfigureAwait(false);
        }
        else
        {
            RefuseIfLost(admission, LostBeforePoolRemoved);
            await RunAsync(beforeTeardown, cancellationToken).ConfigureAwait(false);
        }

        RefuseIfLost(admission, LostBeforePoolRemoved);
        await removeThePool(cancellationToken).ConfigureAwait(false);
        return application is not null;
    }

    private async Task RefuseADeletedPoolAsync(ApplicationType type, Guid id, CancellationToken cancellationToken)
    {
        if (string.Equals(type.TypeId, PluginPoolApplication.TypeId, StringComparison.Ordinal)
            && !await db.PluginPools.AnyAsync(pool => pool.ApplicationId == id, cancellationToken).ConfigureAwait(false))
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Invalid,
                "The pool was deleted while Reeve was deploying it, so nothing was deployed.");
        }
    }

    private static Task RunAsync(Func<CancellationToken, Task>? step, CancellationToken cancellationToken) =>
        step is null ? Task.CompletedTask : step(cancellationToken);

    private async Task RemoveAsync(
        Guid actorUserId, IClusterMutex admission, WorkloadApplication application, bool purgeData, CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeTeardown = null)
    {
        var id = application.Id;
        await RefuseWhileUpdatingAsync(id, "removed", cancellationToken).ConfigureAwait(false);
        RefuseIfLost(admission);
        await RunAsync(beforeTeardown, cancellationToken).ConfigureAwait(false);
        var retention = purgeData ? WorkloadRetention.PurgeAll : WorkloadRetention.RetainAll;
        await lifecycle.BeginUninstallAsync(id, retention, cancellationToken).ConfigureAwait(false);
        var rows = await workloadInstances.ListByPluginInstanceAsync(id, cancellationToken).ConfigureAwait(false);
        if (rows.Any(row => row.State != WorkloadInstanceState.Terminating || row.Retention != retention))
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Busy,
                "Not every workload of the application was marked for teardown with the data choice asked for, so it was not removed. Remove it again.");
        }

        if (admission.Lost.IsCancellationRequested)
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Busy,
                "The application's workloads are being torn down, but this replica lost its hold on the application before it removed it. Remove it again.");
        }

        db.WorkloadApplications.Remove(application);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        if (purgeData && string.Equals(application.TypeId, MediaPlaneApplication.TypeId, StringComparison.Ordinal))
        {
            await db.IntegrationSettings
                .Where(setting => setting.IntegrationKey == MediaPlaneCredentials.IntegrationKey
                    && setting.SettingKey == MediaPlaneCredentials.SettingKey)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }
        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "application.removed", "WorkloadApplication", id, new
            {
                application.TypeId,
                purgeData,
            }),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task RecordOwnerAsync(ApplicationType type, WorkloadApplication application, CancellationToken cancellationToken)
    {
        await using var write = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (type.Singleton)
        {
            await db.Database.AdvisoryXactLockAsync(
                    AdvisoryLockKey.FromHashedText($"application-owner:{type.TypeId}"), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await RefuseASecondSingletonAsync(type, cancellationToken).ConfigureAwait(false);
        }

        db.WorkloadApplications.Add(application);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await write.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RefuseASecondSingletonAsync(ApplicationType type, CancellationToken cancellationToken)
    {
        if (type.Singleton
            && await db.WorkloadApplications.AnyAsync(application => application.TypeId == type.TypeId, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Invalid,
                $"An installation runs one '{type.DisplayName}' application, and it is deployed already. Change or remove the deployed one.");
        }
    }

    private async Task RefuseWhileARemovedApplicationIsTornDownAsync(ApplicationType type, CancellationToken cancellationToken)
    {
        if (!type.Singleton
            && await db.WorkloadApplications.AnyAsync(application => application.TypeId == type.TypeId, cancellationToken)
                .ConfigureAwait(false))
        {
            return;
        }

        var terminating = await workloadInstances.ListByStateAsync(WorkloadInstanceState.Terminating, cancellationToken)
            .ConfigureAwait(false);
        if (terminating.Any(row => string.Equals(row.GroupId, type.TypeId, StringComparison.Ordinal)))
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Busy,
                $"The workloads of a removed '{type.DisplayName}' application are still being torn down. Deploy it again once they are gone.");
        }
    }

    private async Task<IClusterMutex> AdmitSingletonAsync(ApplicationType type, CancellationToken cancellationToken)
        => await mutexes.TryAcquireAsync($"application-deploy:{type.TypeId}", cancellationToken).ConfigureAwait(false)
            ?? throw new ApplicationRefusedException(
                ApplicationRefusedException.Busy,
                $"Another deployment of '{type.DisplayName}' is in progress. Try again once it finishes.");

    private async Task StoreParametersAsync(
        ApplicationType type, Guid id, IReadOnlyDictionary<string, string?> parameters, CancellationToken cancellationToken)
    {
        var rows = await workloadInstances.ListByPluginInstanceAsync(id, cancellationToken).ConfigureAwait(false);
        foreach (var row in rows)
        {
            var workload = type.Deployment.Workloads
                .FirstOrDefault(candidate => string.Equals(candidate.Id, row.WorkloadId, StringComparison.Ordinal));
            if (workload is not null)
            {
                await lifecycle.SetParametersAsync(
                        row.Id, WorkloadDeploymentParameterScope.ForWorkload(workload, parameters), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task<IClusterMutex> AdmitChangeAsync(Guid id, CancellationToken cancellationToken)
        => await mutexes.TryAcquireAsync($"application-change:{id}", cancellationToken).ConfigureAwait(false)
            ?? throw new ApplicationRefusedException(
                ApplicationRefusedException.Busy,
                "Another change to the application is in progress. Try again once it finishes.");

    private const string LostAfterPoolReplicasWritten =
        "The hold on the pool was lost after its workloads were given the new count; the pool's row was not updated. Set the count again.";

    private const string LostBeforeDeployText =
        "This replica lost its hold on the application before it deployed it, so nothing was deployed. Try again.";

    private static void RefuseIfLost(
        IClusterMutex admission,
        string message = "This replica lost its hold on the application before the change was written, so nothing was changed. Try again.")
    {
        if (admission.Lost.IsCancellationRequested)
        {
            throw new ApplicationRefusedException(ApplicationRefusedException.Busy, message);
        }
    }

    private async Task SettleConsentAsync(
        IClusterMutex admission,
        Guid id,
        ConsentedDeploymentProfile written,
        ConsentedDeploymentProfile prior,
        bool onlyWithoutUpdate)
    {
        if (admission.Lost.IsCancellationRequested)
        {
            return;
        }

        try
        {
            if (onlyWithoutUpdate
                && await activeIntents.GetActiveIntentIdAsync(id, CancellationToken.None).ConfigureAwait(false) is not null)
            {
                return;
            }

            await PutConsentBackAsync(id, written, prior).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogConsentNotPutBack(logger, exception, id);
        }
    }

    private async Task PutConsentBackAsync(Guid id, ConsentedDeploymentProfile written, ConsentedDeploymentProfile prior)
    {
        db.ChangeTracker.Clear();
        var application = await db.WorkloadApplications
            .FirstOrDefaultAsync(candidate => candidate.Id == id, CancellationToken.None).ConfigureAwait(false);
        if (application is null
            || !string.Equals(
                ConsentColumnJson.SerializeProfileOrEmpty(application.ConsentedProfile),
                ConsentColumnJson.SerializeProfileOrEmpty(written),
                StringComparison.Ordinal))
        {
            return;
        }

        application.RecordConsent(prior, clock.UtcNow);
        await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task RefuseWhileUpdatingAsync(Guid id, string what, CancellationToken cancellationToken)
    {
        if (await activeIntents.GetActiveIntentIdAsync(id, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Busy,
                $"The application is being updated, so it is not {what}. Wait for the update to finish, or abandon it, then try again.");
        }
    }

    private sealed record UpdateTarget(
        WorkloadApplication Application,
        ApplicationType Type,
        string FromVersion,
        IReadOnlyList<WorkloadInstance> Rows,
        WorkloadProviderId Provider);

    private async Task<UpdateTarget> RequireUpdateTargetAsync(Guid id, bool tracked, CancellationToken cancellationToken)
    {
        var application = await FindAsync(id, tracked, cancellationToken).ConfigureAwait(false);
        var type = catalog.Find(application.TypeId)
            ?? throw new ApplicationRefusedException(
                ApplicationRefusedException.Invalid,
                $"This build of Reeve has no application type '{application.TypeId}', so there is nothing to update the application to.");
        var fromVersion = (await groups.GetAsync(application.TypeId, cancellationToken).ConfigureAwait(false))?.InstalledVersion
            ?? throw new ApplicationRefusedException(
                ApplicationRefusedException.Invalid,
                "Reeve has no record of the version the application's workloads run, so it cannot be updated. Remove it and deploy it again.");
        if (string.Equals(fromVersion, type.Version, StringComparison.Ordinal)
            || string.Equals(await RecordedDeploymentJsonAsync(type.TypeId, fromVersion, cancellationToken).ConfigureAwait(false),
                type.DeploymentJson, StringComparison.Ordinal))
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Invalid,
                $"The application runs the manifest this build of Reeve has already (version {fromVersion}); there is nothing to update.");
        }

        await RefuseSplitBuildsAsync(cancellationToken).ConfigureAwait(false);
        return await TargetOfAsync(application, type, fromVersion, cancellationToken).ConfigureAwait(false);
    }

    private async Task RefuseSplitBuildsAsync(CancellationToken cancellationToken)
    {
        if (await hostBuilds.FindSplitAsync(cancellationToken).ConfigureAwait(false) is { } split)
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Held,
                $"{split.Description} An application is updated only while every replica runs one build of Reeve; update it then.");
        }
    }

    private async Task<UpdateTarget> TargetOfAsync(
        WorkloadApplication application, ApplicationType type, string fromVersion, CancellationToken cancellationToken)
    {
        var rows = (await workloadInstances.ListByPluginInstanceAsync(application.Id, cancellationToken).ConfigureAwait(false))
            .Where(row => row.State != WorkloadInstanceState.Terminating)
            .ToList();
        var provider = rows.Select(row => row.Provider).FirstOrDefault(bound => bound is not null)
            ?? (await orchestratorSettings.GetAsync(cancellationToken).ConfigureAwait(false)).EffectiveProvider;
        return new UpdateTarget(application, type, fromVersion, rows, provider);
    }

    private async Task<WorkloadRequirementsRead> ReadUpdateAsync(
        UpdateTarget target, IReadOnlyDictionary<string, string?>? parameters, CancellationToken cancellationToken)
    {
        var result = await requirements.ForUpdateAsync(
                target.Application.Id, target.Type.Version, parameters, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return result is { Status: WorkloadRequirementsStatus.Found, Read: { } read }
            ? read
            : throw new ApplicationRefusedException(
                ApplicationRefusedException.Invalid,
                result.Message ?? $"What the update of the application to {target.Type.Version} requires could not be read ({result.Status}).");
    }

    private static IReadOnlyDictionary<string, string?> CandidateParameters(
        IReadOnlyList<WorkloadInstance> rows, IReadOnlyDictionary<string, string?>? submitted)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var row in rows.OrderBy(row => row.WorkloadId, StringComparer.Ordinal))
        {
            foreach (var (name, value) in row.GetResolvedParameters())
            {
                values.TryAdd(name, value);
            }
        }

        foreach (var (name, value) in submitted ?? NoValues)
        {
            values[name] = value;
        }

        return values;
    }

    private async Task<string?> RecordedDeploymentJsonAsync(string typeId, string version, CancellationToken cancellationToken)
        => await db.WorkloadApplicationReleases.AsNoTracking()
            .Where(release => release.TypeId == typeId && release.Version == version)
            .Select(release => release.DeploymentJson)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    private ConsentedDeploymentProfile JoinedConsent(
        UpdateTarget target,
        ConsentedDeploymentProfile recorded,
        IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> required,
        IReadOnlyDictionary<string, string?>? submitted)
    {
        var effective = new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal);
        foreach (var workload in target.Type.Deployment.Workloads)
        {
            var values = new Dictionary<string, string?>(
                target.Rows.FirstOrDefault(row => row.WorkloadId == workload.Id)?.GetResolvedParameters() ?? NoValues,
                StringComparer.Ordinal);
            foreach (var (name, value) in WorkloadDeploymentParameterScope.ForWorkload(workload, submitted ?? NoValues))
            {
                values[name] = value;
            }

            effective[workload.Id] = values;
        }

        var derived = WorkloadDeploymentConsent.DeriveEffectiveConsentedDeploymentProfile(
            target.Type.Deployment, effective, providers.Describe(target.Provider));
        var workloads = new Dictionary<string, WorkloadPrivilegeRequirements>(recorded.Workloads, StringComparer.Ordinal);
        var names = new Dictionary<string, IReadOnlyList<string>>(recorded.AttachmentNames, StringComparer.Ordinal);
        foreach (var (workloadId, desired) in required)
        {
            if (!recorded.Workloads.TryGetValue(workloadId, out var consented))
            {
                workloads[workloadId] = desired;
            }
            else if (!consented.Covers(desired, out _))
            {
                workloads[workloadId] = TypeWorkloadRequirementsJoin.Join(consented, desired)
                    ?? throw new ApplicationRefusedException(
                        ApplicationRefusedException.Invalid,
                        $"What version {target.Type.Version} requires of '{workloadId}' conflicts with what the application was allowed so far (its kind, network mode, node-local state, group or volumes), so the update cannot be consented to alongside it. Remove the application and deploy it again.");
            }

            if (derived.AttachmentNames.TryGetValue(workloadId, out var attachments))
            {
                names[workloadId] = attachments;
            }
            else
            {
                names.Remove(workloadId);
            }
        }

        return recorded with { Workloads = workloads, AttachmentNames = names };
    }

    private static bool WidensConsent(
        IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> required, ConsentedDeploymentProfile recorded)
        => required.Any(entry => !(recorded.Workloads.TryGetValue(entry.Key, out var consented) && consented.Covers(entry.Value, out _)));

    private static bool WidensIntoPrivilege(
        IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> required, ConsentedDeploymentProfile recorded)
        => required.Any(entry => PrivilegedWideningJudge.Widens(entry.Value)
            && !(recorded.Workloads.TryGetValue(entry.Key, out var consented) && consented.Covers(entry.Value, out _)));

    private ApplicationType RequireType(string typeId)
        => catalog.Find(typeId) ?? throw new ApplicationNotFoundException($"This build of Reeve has no application type '{typeId}'.");

    private async Task<WorkloadApplication> FindAsync(Guid id, bool tracked, CancellationToken cancellationToken)
    {
        var query = tracked ? db.WorkloadApplications : db.WorkloadApplications.AsNoTracking();
        return await query.FirstOrDefaultAsync(application => application.Id == id, cancellationToken).ConfigureAwait(false)
            ?? throw new ApplicationNotFoundException($"No application '{id}' is deployed.");
    }

    private async Task<WorkloadRequirementsRead> ReadInstallAsync(
        ApplicationType type, IReadOnlyDictionary<string, string?> parameters, CancellationToken cancellationToken)
    {
        var result = await requirements.ForInstallAsync(
            new WorkloadInstallRequirementsQuery
            {
                GroupId = type.TypeId,
                SourceKey = ApplicationManifestSource.SourceKey,
                Version = type.Version,
                Parameters = parameters,
            },
            cancellationToken).ConfigureAwait(false);
        return result is { Status: WorkloadRequirementsStatus.Found, Read: { } read }
            ? read
            : throw new ApplicationRefusedException(
                ApplicationRefusedException.Invalid,
                result.Message ?? $"The requirements of application type '{type.TypeId}' could not be read ({result.Status}).");
    }

    private async Task RecordReleaseAsync(ApplicationType type, CancellationToken cancellationToken)
        => await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO core.workload_application_releases (type_id, version, deployment_json, recorded_at_utc)
                 VALUES ({type.TypeId}, {type.Version}, {type.DeploymentJson}, {clock.UtcNow})
                 ON CONFLICT (type_id, version) DO NOTHING
                 """,
                cancellationToken)
            .ConfigureAwait(false);

    private async Task<ApplicationDto> ToDtoAsync(WorkloadApplication application, CancellationToken cancellationToken)
    {
        var version = (await groups.GetAsync(application.TypeId, cancellationToken).ConfigureAwait(false))?.InstalledVersion;
        var release = version is null
            ? null
            : await db.WorkloadApplicationReleases.AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.TypeId == application.TypeId && candidate.Version == version, cancellationToken)
                .ConfigureAwait(false);
        return await ToDtoAsync(application, version, release?.DeploymentJson, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ApplicationDto> ToDtoAsync(
        WorkloadApplication application, string? version, string? deploymentJson, CancellationToken cancellationToken)
    {
        var rows = await workloadInstances.ListByPluginInstanceAsync(application.Id, cancellationToken).ConfigureAwait(false);
        var available = catalog.Find(application.TypeId);
        return new ApplicationDto
        {
            Id = application.Id,
            TypeId = application.TypeId,
            DisplayName = application.DisplayName,
            Enabled = application.IsEnabled,
            CreatedAtUtc = application.CreatedAtUtc,
            Version = version,
            DeploymentJson = deploymentJson,
            AvailableVersion = version is not null
                && available is not null
                && !string.Equals(version, available.Version, StringComparison.Ordinal)
                && !string.Equals(deploymentJson, available.DeploymentJson, StringComparison.Ordinal)
                    ? available.Version
                    : null,
            UpdateIntentId = await activeIntents.GetActiveIntentIdAsync(application.Id, cancellationToken).ConfigureAwait(false),
            Workloads = [.. rows
                .OrderBy(row => row.WorkloadId, StringComparer.Ordinal)
                .Select(row => new ApplicationWorkloadDto
                {
                    WorkloadInstanceId = row.Id,
                    WorkloadId = row.WorkloadId,
                    State = row.State.ToString(),
                })],
        };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The update of application {ApplicationId} did not start, and the consent it recorded could not be put back; it stays recorded.")]
    private static partial void LogConsentNotPutBack(ILogger logger, Exception exception, Guid applicationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Started the update of application {ApplicationId} of type '{TypeId}' from version {FromVersion} to {ToVersion}.")]
    private static partial void LogUpdateStarted(ILogger logger, Guid applicationId, string typeId, string fromVersion, string toVersion);

    [LoggerMessage(Level = LogLevel.Information, Message = "Started updating {Count} plugin pools together from version {FromVersion} to {ToVersion} in cohort {CohortId}.")]
    private static partial void LogPoolsUpdateStarted(ILogger logger, int count, string fromVersion, string toVersion, Guid? cohortId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deployed application {ApplicationId} of type '{TypeId}' at version {Version}.")]
    private static partial void LogDeployed(ILogger logger, Guid applicationId, string typeId, string version);
}
