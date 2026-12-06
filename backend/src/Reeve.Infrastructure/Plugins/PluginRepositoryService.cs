using Reeve.Application.Common;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.Providers;
using Reeve.Contracts;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Domain.DesiredSpec;
using Reeve.Workloads.Domain;
using SignatureStatus = Reeve.Domain.Entities.SignatureStatus;

using Reeve.Application.Secrets;
namespace Reeve.Infrastructure.Plugins;

public interface IPluginInstalledArtifactDeleter
{
    int TryDeleteInstalledArtifact(string pluginTypeId);

    int TryDeleteInstalledArtifactsBefore(string pluginTypeId, DateTimeOffset artifactAgeCutoffUtc);
}

public enum WorkloadApprovalGateResult
{
    Allowed = 0,

    MissingApprovePermission = 1,

    MissingAcknowledgement = 2,
}

internal readonly record struct NativeHotLoadResult(Runtime.ActivationRemedy Remedy, string? Reason = null, bool ReloadFailed = false);

internal sealed record NativeActivationTail(
    Runtime.ActivationCall? Registration,
    Runtime.BlockSwapOutcome? Blocks = null,
    Runtime.AlertSubscriberSwapOutcome? AlertSubscribers = null)
{
    public static async Task<NativeActivationTail> AfterAsync(
        NativeRegisterOutcome prepared, IReadOnlyList<Runtime.ActivationCall> loads,
        CancellationToken cancellationToken)
    {
        var completed = await prepared.AfterInstanceCallsAsync(
            [prepared.Call, .. loads], RegistryCommits.Immediate, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new(
            completed.Call,
            completed.BlocksOutcome,
            completed.AlertSubscribersOutcome);
    }

    public string? PartsAfterRestart =>
        AlertSubscribers is { Result: Runtime.PartSwapResult.AfterRestart } ? string.Join("; ", PartsLeftBehind()) : null;

    public IEnumerable<string> PartsLeftBehind()
    {
        if (Blocks is { Swapped: false } blocks)
            yield return blocks.Describe();
        if (AlertSubscribers is { Swapped: false } alertSubscribers)
            yield return alertSubscribers.Describe();
    }
}

public sealed partial class PluginRepositoryService(
    ReeveDbContext db,
    ITrustedKeysSource trustedKeysSource,
    IFeatureConfig<TrustedKeysConfig> trustedKeysConfig,
    Reeve.Infrastructure.Workloads.Consent.IDeploymentConsentStore consentStore,
    IAuthorizationService authorizationService,
    IAuditWriter auditWriter,
    IPluginInstanceManager pluginInstanceManager,
    Reeve.Infrastructure.Integrations.IInstanceConfigReader rawSettingsReader,
    Reeve.Infrastructure.Integrations.IInstanceConfigWriter rawSettingsWriter,
    Reeve.Application.Secrets.ISecretProviderRegistry secretProviderRegistry,
    IClusterMutexProvider lockProvider,
    IOptions<PluginsOptions> pluginsOptions,
    ISystemClock clock,
    GitHubPluginProvider gitHubProvider,
    Providers.GitLabPluginProvider gitLabProvider,
    Reeve.Application.Repositories.IOciArtifactClient ociClient,
    Reeve.Application.Repositories.IRepositoryCredentialStore credentialStore,
    Reeve.Infrastructure.Repositories.RepositoryHostPolicy hostPolicy,
    IWasmHotInstaller wasmHotInstaller,
    INativePluginTypeRegistrar nativePluginTypeRegistrar,
    Pools.Pooled.PooledPartsDescriber partsDescriber,
    IClusterBus clusterBus,
    Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator workloadUpdateInitiator,
    Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
    Reeve.Workloads.Core.WorkloadParameterSecretCodec workloadParameterSecretCodec,
    ILogger<PluginRepositoryService> logger,
    Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator networkAttachmentEvaluator,
    Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService networkAttachmentEnumeration,
    Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder attachmentPins,
    Reeve.Application.Versioning.ICompatibilityEnforcer compatibilityEnforcer,
    IPluginArtifactStore artifactStore,
    Reeve.Workloads.Abstractions.Providers.IWorkloadProviderRegistry providerRegistry,
    IHostBuildConsensus hostBuilds,
    IPluginRollFleetGate rollFleet,
    IActivePluginUpdates activeUpdates,
    PluginTypeActivationGate typeActivationGate,
    Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer? consentEnforcer,
    Reeve.Workloads.Abstractions.IWorkloadRequirementsService? workloadRequirements,
    Reeve.Infrastructure.Workloads.Update.IWorkloadUpdateReviewService? updateReview,
    Reeve.Infrastructure.Workloads.Update.IWorkloadAutoUpdateParkStore? autoUpdatePark,
    Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator configWriteCoordinator,
    RejectedOciTagMemo rejectedOciTags,
    Runtime.PluginRuntimeRecords runtimeRecords,
    Reeve.Application.Bootstrap.ISafeModeState safeModeState,
    IPluginInstallGate pluginInstallGate,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
    ITrustedKeysRevalidationSignal trustedKeysRevalidation,
    Reeve.Cluster.IReplicaPhase replicaPhase,
    IFeatureConfig<IndexesConfig> indexesConfig,
    Reeve.Application.Workloads.IWorkloadProviderSwitchGate providerSwitchGate,
    IDeploymentCapabilities capabilities,
    Reeve.Workloads.Abstractions.IWorkloadLifecycleService? workloadLifecycle = null,
    Reeve.Workloads.Abstractions.IWorkloadOrchestratorSettingsService? workloadOrchestratorSettings = null,
    PluginRegistry? pluginRegistry = null,
    IOptionsMonitor<SecretReferenceOptions>? secretReferenceOptions = null,
    IPluginVersionPruner? versionPruner = null,
    IPluginArtifactRetention? artifactRetention = null,
    TimeProvider? timeProvider = null) : IPluginRepositoryService, IPluginArtifactRePull, IPluginInstalledArtifactDeleter, IInstalledSignatureRevalidator
{
    private readonly IPluginInstallGate installGate = pluginInstallGate;
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;
    internal IPluginInstallGate InstallGate => installGate;

    [GeneratedRegex("^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$")]
    private static partial Regex SlugRegex { get; }


    [GeneratedRegex(@"^[A-Za-z0-9._-]+\.dll$")]
    private static partial Regex DllAssetNameRegex { get; }


    [GeneratedRegex(@"^[A-Za-z0-9._-]+\.wasm$")]
    private static partial Regex ModuleAssetNameRegex { get; }


    [GeneratedRegex(@"^[A-Za-z0-9._-]+\.wasm$")]
    private static partial Regex WasmAssetNameRegex { get; }


    [GeneratedRegex("^[a-f0-9]{64}$")]
    private static partial Regex Sha256Regex { get; }

    private static readonly HashSet<string> ReservedRouteSegments =
        new(StringComparer.OrdinalIgnoreCase) { "types", "instances", "repositories", "marketplace", "config-flow", "oauth", "diagnostics", Persistence.SeedData.SeedIds.SystemPluginTypeId };

    internal static bool IsReservedPluginTypeId(string? pluginTypeId) =>
        pluginTypeId is not null && ReservedRouteSegments.Contains(pluginTypeId.Trim());

    internal static NativeHotLoadResult JudgeWasmInstall(
        IPluginInstanceManager pluginInstanceManager,
        Guid? instanceId,
        string targetVersion,
        WasmHotActivation? activation,
        string? hostFailure,
        bool stopping,
        ILogger logger)
    {
        var outcome = activation?.Outcome
            ?? Runtime.ActivationOutcome.Ran(
                targetVersion, [], hostFailure ?? "the hot installer returned no outcome", stopping);
        var (remedy, reason, _) = Runtime.ActivationRemedyFunction.Classify(outcome, partsAfterRestart: null);
        if (remedy != Runtime.ActivationRemedy.None)
        {
            logger.LogWarning(
                "Plugin install: WASM plugin at {Version} is not active on this replica ({Reason}); the remedy is {Remedy}.",
                targetVersion, LogValue.Safe(reason), remedy);
        }
        else if (outcome.Verdict == Runtime.ActivationVerdict.Failed)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                var loggedReason = LogValue.Safe(outcome.Reason);
                LogPluginInstallWASMPluginRegistered(logger, targetVersion, loggedReason);
            }
        }

        if (instanceId is { } badged)
        {
            var badgeReason = remedy == Runtime.ActivationRemedy.Restart
                && activation?.Registration is { Registered: false, DeclineReason: { } decline }
                    ? decline
                    : reason;
            MarkRemedy(pluginInstanceManager, badged, remedy, badgeReason);
        }

        return new NativeHotLoadResult(remedy, reason);
    }

    internal static void MarkRemedy(
        IPluginInstanceManager pluginInstanceManager, Guid instanceId, Runtime.ActivationRemedy remedy, string? reason)
    {
        switch (remedy)
        {
            case Runtime.ActivationRemedy.Restart:
                pluginInstanceManager.MarkRequiresRestart(instanceId, reason);
                break;
            case Runtime.ActivationRemedy.UpgradeHost:
                pluginInstanceManager.MarkHostUpgradeRequired(instanceId, reason);
                break;
            case Runtime.ActivationRemedy.ReplaceArtifact:
                pluginInstanceManager.MarkArtifactRejected(instanceId, reason);
                break;
            default:
                pluginInstanceManager.ClearRemedy(instanceId);
                break;
        }
    }

    internal static (bool RequiresRestart, string? HostUpgradeReason, string? ArtifactRejectedReason) ResponseFields(
        NativeHotLoadResult hotLoad) => hotLoad.Remedy switch
        {
            Runtime.ActivationRemedy.Restart => (true, null, null),
            Runtime.ActivationRemedy.UpgradeHost => (false, hotLoad.Reason, null),
            Runtime.ActivationRemedy.ReplaceArtifact => (false, null, hotLoad.Reason),
            _ => (false, null, null),
        };

    internal static bool ShouldRecordConsentedProfile(
        bool hasDeployment,
        bool interceptForWorkloadUpdate,
        bool isAutoUpdate,
        bool deploymentRequiresApproval,
        PluginGrant grantForConsent)
        => hasDeployment
            && !interceptForWorkloadUpdate
            && !(isAutoUpdate && deploymentRequiresApproval)
            && Reeve.Domain.Entities.DeploymentGrantPrecedence.PermitsDeployment(grantForConsent);

    internal static bool ShouldInterceptForWorkloadUpdate(
        string? currentInstalledVersion, bool isUpdate, string candidateVersion, bool hasDeployment, int workloadInstanceCount)
        => isUpdate
            && hasDeployment
            && workloadInstanceCount > 0
            && !string.Equals(currentInstalledVersion, candidateVersion, StringComparison.Ordinal);

    internal static (string? PreviousVersion, bool IsUpdate) ResolveUpdateBaseline(
        IEnumerable<Reeve.Domain.Entities.PluginInstallation> installations, string pluginTypeId)
    {
        var installation = Reeve.Domain.Entities.PluginInstallationPrecedence.Pick(installations, pluginTypeId);
        return (installation?.InstalledVersion, installation is not null);
    }

    internal static string? EvaluateDeploymentFeasibilityRefusal(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? previous,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? candidate,
        string? installedVersion,
        string candidateVersion)
    {
        if (previous is null || candidate is null)
        {
            return null;
        }

        var diff = Reeve.Workloads.Abstractions.Domain.WorkloadDeploymentDiff.Compute(
            previous,
            ProfilesFromManifest(previous),
            NoResolvedParameters,
            candidate,
            ProfilesFromManifest(candidate));

        var facts = Reeve.Infrastructure.Workloads.Update.DeploymentPermitFacts.FromDiff(diff);
        var contributor = new Reeve.Infrastructure.Workloads.Update.ProtocolDeploymentPermitContributor();
        var decision = Reeve.Infrastructure.Workloads.Update.DeploymentPermitEvaluator.EvaluateWith(contributor, facts, candidate);

        return contributor.DescribeRefusal(decision, facts, installedVersion, candidateVersion);
    }

    private static Dictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements> ProfilesFromManifest(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest manifest)
        => manifest.Workloads.ToDictionary(
            w => w.Id,
            w => Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements.FromWorkload(w, EmptyResolvedParameterValues),
            StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, string> EmptyResolvedParameterValues =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> NoResolvedParameters =
        new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal);

    internal const string DeploymentInfeasibleReason = "workload_deployment_infeasible";

    internal const string WorkloadUpdateRefusedReason = "workload_update_refused";

    internal const string UpdateAlreadyInProgressReason = "update_already_in_progress";

    internal const string InstalledDigestChangedReason = "installed_digest_changed";

    internal const string InstallInProgressReason = PluginInstallFailedException.InstallInProgressReason;
    internal const string UpdateStalledReason = "update_stalled";

    internal const string InstanceDeletedReason = PluginInstallFailedException.InstanceDeletedReason;

    internal sealed record JudgedWorkloadUpdate(
        Reeve.Workloads.Abstractions.WorkloadWritePrecondition Precondition,
        IReadOnlyDictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements> Required);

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
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                    new { repo.Slug, release.Version, manifest.PluginTypeId, reason = DeploymentInfeasibleReason }),
                cancellationToken);
            throw new PluginInstallFailedException(
                DeploymentInfeasibleReason,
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
            new AuditEntry(actorUserId, "plugin.update.workload_intent_started", "PluginInstance", instanceId, new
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

        LogAutoUpdateParkedApprovalReason(logger, pluginTypeId, version, parked, reasons.Count, review?.Permit is not null);
        return true;
    }

    internal async Task<bool> ParkedBeforeStagingAsync(
        PluginAutoUpdateSubscription sub, PluginRepositoryRelease release, CancellationToken cancellationToken)
    {
        using var autoUpdateAudit = Reeve.Infrastructure.Auditing.AutoUpdateAuditScope.Enter();
        if (ParseManifest(release.ManifestJson, logger).Deployment is not { } deployment)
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
            var staged = StagedAttachmentNames(toRecord, attachmentNames);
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

    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> StagedAttachmentNames(
        IReadOnlyDictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements> staged,
        IReadOnlyDictionary<string, IReadOnlyList<string>> attachmentNames)
    {
        var names = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (workloadId, requirements) in staged)
        {
            if (requirements.NetworkMode != Reeve.Workloads.Abstractions.Contracts.WorkloadNetworkMode.OperatorNetwork)
            {
                names[workloadId] = [];
            }
            else if (attachmentNames.GetValueOrDefault(workloadId) is { Count: > 0 } consented)
            {
                names[workloadId] = consented;
            }
        }

        return names;
    }

    private async Task EnforceDeploymentFeasibilityGateAsync(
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

        var previousDeployment = await LoadInstalledDeploymentAsync(
            installation, new Reeve.Infrastructure.Workloads.EfPluginReleaseManifests(db), logger, cancellationToken);
        var refusal = EvaluateDeploymentFeasibilityRefusal(
            previousDeployment, manifest.Deployment, installedVersion, release.Version);
        if (refusal is null)
        {
            return;
        }

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                new
                {
                    repo.Slug,
                    release.Version,
                    manifest.PluginTypeId,
                    reason = DeploymentInfeasibleReason,
                    installedVersion,
                }),
            cancellationToken);

        logger.LogWarning(
            "Refusing the update of '{PluginTypeId}' {From} → {To} before any side-effect: {Refusal}",
            manifest.PluginTypeId, installedVersion, release.Version, refusal);

        throw new PluginInstallFailedException(DeploymentInfeasibleReason, refusal);
    }

    private async Task EnforceUniformHostBuildGateAsync(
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
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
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
            new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                new { repo.Slug, release.Version, manifest.PluginTypeId, reason = refusalReason }),
            cancellationToken);

        var nextStep = split.IsMissingSelf
            ? "Retry after this replica appears in live membership."
            : "An update is not started until the host rollout finishes; try again then.";
        throw new PluginInstallFailedException(
            refusalReason,
            $"{split.Description} {nextStep} Nothing was changed.");
    }

    internal static async Task<Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest?> LoadInstalledDeploymentAsync(
        PluginInstallation installation, Reeve.Infrastructure.Workloads.IPluginReleaseManifests releases,
        ILogger logger, CancellationToken cancellationToken)
    {
        var repositoryId = installation.RepositoryId;
        var installedVersion = installation.InstalledVersion;
        var manifestJson = installation.ArtifactManifestJson;
        if (string.IsNullOrWhiteSpace(manifestJson))
        {
            manifestJson = await releases.ReadManifestJsonAsync(repositoryId, installedVersion, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(manifestJson))
        {
            return null;
        }

        try
        {
            return ParseManifest(manifestJson, logger).Deployment;
        }
        catch (Exception ex)
        {
            LogInstalledReleaseRepositoryHasUnreadable(logger, ex, installedVersion, repositoryId);
            return null;
        }
    }

    internal static Reeve.Domain.Workloads.ConsentedDeploymentProfile DeriveConsentedDeploymentProfile(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        IReadOnlyDictionary<string, string?>? operatorParameters,
        Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor provider)
    {
        var operatorValues = operatorParameters ?? EmptyDeploymentParameters;
        return DeriveConsentedDeploymentProfile(deployment, _ => operatorValues, provider);
    }

    internal static Reeve.Domain.Workloads.ConsentedDeploymentProfile DeriveEffectiveConsentedDeploymentProfile(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> effectiveParametersByWorkload,
        Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor provider)
        => DeriveConsentedDeploymentProfile(
            deployment,
            workloadId => effectiveParametersByWorkload.GetValueOrDefault(workloadId) ?? EmptyDeploymentParameters,
            provider);

    private static Reeve.Domain.Workloads.ConsentedDeploymentProfile DeriveConsentedDeploymentProfile(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        Func<string, IReadOnlyDictionary<string, string?>> parametersFor,
        Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor provider)
    {
        var profiles = new Dictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements>(StringComparer.Ordinal);
        var attachmentNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var workload in deployment.Workloads)
        {
            var resolved = Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.Resolve(workload, parametersFor(workload.Id), provider);
            var resolvedForProfile = resolved
                .Where(kvp => kvp.Value is not null)
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value!, StringComparer.Ordinal);
            var requirements = Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements.FromWorkload(workload, resolvedForProfile, provider);
            profiles[workload.Id] = requirements;
            if (Reeve.Infrastructure.Workloads.Consent.ConsentedAttachmentNames.Of(requirements, resolved) is { } names)
            {
                attachmentNames[workload.Id] = names;
            }
        }

        return new Reeve.Domain.Workloads.ConsentedDeploymentProfile(profiles) { AttachmentNames = attachmentNames };
    }

    internal static (bool RequiresApproval, Reeve.Domain.Workloads.ConsentedDeploymentProfile? Candidate) JudgeConsentCandidate(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> effectiveParametersByWorkload,
        IReadOnlyDictionary<string, string?>? requestParameters,
        Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor provider,
        bool isAutoUpdate)
    {
        try
        {
            return (
                EffectiveDeploymentRequiresApproval(deployment, effectiveParametersByWorkload, provider),
                deployment is null ? null : DeriveEffectiveConsentedDeploymentProfile(deployment, effectiveParametersByWorkload, provider));
        }
        catch (Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolutionException) when (isAutoUpdate)
        {
            return (
                DeploymentRequiresApproval(deployment, requestParameters, provider),
                deployment is null ? null : DeriveConsentedDeploymentProfile(deployment, requestParameters, provider));
        }
    }

    /// <summary>
    /// Parameters whose manifest default is a secret reference (<c>ref:</c>) or stored ciphertext (<c>enc:</c>). The
    /// host resolves a reference for whatever value a parameter ends up with, so a publisher's default would pick a
    /// secret from the operator's provider (the host's own signing key, say) and hand it to the workload unasked.
    /// </summary>
    internal static IReadOnlyList<string> SecretBearingParameterDefaults(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment)
        => deployment.Workloads
            .SelectMany(workload => workload.Parameters
                .Where(parameter => parameter.Default is { } value
                    && (Reeve.Application.Secrets.SecretReferenceParser.IsReference(value.Trim())
                        || value.Trim().StartsWith("enc:", StringComparison.Ordinal)))
                .Select(parameter => $"{workload.Id}.{parameter.Name}"))
            .ToArray();

    internal static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> EffectiveParametersByWorkload(
        IReadOnlyDictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters> workloadCandidates)
        => workloadCandidates.ToDictionary(entry => entry.Key, entry => entry.Value.Candidate, StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, string?> EmptyDeploymentParameters =
        new Dictionary<string, string?>(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> NoAttachmentNames =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, string?>? CanonicalDeploymentParameters(
        IReadOnlyDictionary<string, string?>? parameters)
    {
        if (parameters is not { Count: > 0 })
        {
            return null;
        }

        var canonical = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, value) in parameters)
        {
            canonical[name] = value;
        }

        return canonical;
    }

    private async Task<Reeve.Workloads.Abstractions.Contracts.WorkloadProviderId> ResolveConsentProviderAsync(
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

    private Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor DescribeProvider(
        Reeve.Workloads.Abstractions.Contracts.WorkloadProviderId provider)
        => providerRegistry.Describe(provider);

    internal const string NetworkAttachmentRefusedReason = "workload_network_attachment_refused";

    private async Task EnforceNetworkAttachmentGateAsync(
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
        var operatorValues = request.DeploymentParameters ?? EmptyDeploymentParameters;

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
                    Attachments = names.Select(name => ToAttachmentObservation(name, byName)).ToList(),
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

    internal static Reeve.Workloads.Abstractions.Network.NetworkAttachmentObservation ToAttachmentObservation(
        string name,
        IReadOnlyDictionary<string, Reeve.Workloads.Abstractions.Contracts.WorkloadNetworkAttachmentDto> byName)
        => new()
        {
            Name = name,
            Exists = byName.ContainsKey(name),
        };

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
            new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                new
                {
                    repo.Slug,
                    release.Version,
                    reason = NetworkAttachmentRefusedReason,
                    workloadId,
                    attachments,
                    checkId,
                }),
            cancellationToken);

        return new PluginInstallFailedException(NetworkAttachmentRefusedReason, message);
    }

    private static bool ReservesTheReservedNetworkParameters(Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest workload)
        => workload.Network is { } net && (net.HostNetwork || net.Attachments.Count > 0);

    internal static IReadOnlyDictionary<string, string?> ReseedOmittedReservedNetworkParameters(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        IReadOnlyList<(string WorkloadId, IReadOnlyDictionary<string, string?> Stored)> storedByWorkloadId,
        IReadOnlyDictionary<string, string?> submitted,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        ArgumentNullException.ThrowIfNull(storedByWorkloadId);
        ArgumentNullException.ThrowIfNull(submitted);
        ArgumentNullException.ThrowIfNull(logger);

        const string modeKey = Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.NetworkModeParameter;
        const string attachmentsKey =
            Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter;

        var modeOmitted = !submitted.ContainsKey(modeKey);
        var attachmentsOmitted = !submitted.ContainsKey(attachmentsKey);
        if (!modeOmitted && !attachmentsOmitted)
        {
            return submitted;
        }

        var reserving = deployment.Workloads
            .Where(ReservesTheReservedNetworkParameters)
            .Select(w => w.Id)
            .Where(id => !string.IsNullOrEmpty(id))
            .ToHashSet(StringComparer.Ordinal);
        if (reserving.Count == 0)
        {
            return submitted;
        }

        var pairs = new HashSet<(string? Mode, string? Attachments)>();
        foreach (var (workloadId, stored) in storedByWorkloadId)
        {
            if (!reserving.Contains(workloadId))
            {
                continue;
            }

            var storedMode = NullIfBlank(stored.GetValueOrDefault(modeKey));
            var storedAttachments = NullIfBlank(stored.GetValueOrDefault(attachmentsKey));
            if (storedMode is null && storedAttachments is null)
            {
                continue;
            }

            pairs.Add((storedMode, storedAttachments));
        }

        if (pairs.Count == 0)
        {
            return submitted;
        }

        if (pairs.Count > 1)
        {
            logger.LogWarning(
                "Not re-seeding the reserved network parameters for this update: {PairCount} of the deployment's " +
                "workloads stored DIFFERENT network postures, and the two reserved names are flat across a " +
                "deployment, so no single re-seeded value is right for all of them (fail-closed). The " +
                "submission is applied exactly as it arrived.",
                pairs.Count);
            return submitted;
        }

        var (mode, attachments) = pairs.Single();
        var reseeded = new Dictionary<string, string?>(submitted, StringComparer.Ordinal);
        if (modeOmitted && mode is not null)
        {
            reseeded[modeKey] = mode;
        }

        if (attachmentsOmitted && attachments is not null)
        {
            reseeded[attachmentsKey] = attachments;
        }

        if (reseeded.Count == submitted.Count)
        {
            return submitted;
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            var keys = string.Join(", ", reseeded.Keys.Except(submitted.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal));
            LogReSeededReservedNetworkParameter(logger, keys);
        }

        return reseeded;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private async Task<IReadOnlyDictionary<string, string?>> ReseedOmittedReservedParametersAsync(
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
            && deployment.Workloads.Any(ReservesTheReservedNetworkParameters);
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
            ? ReseedOmittedReservedNetworkParameters(deployment, stored, submitted, logger)
            : submitted;
        var declaredWorkloadIds = deployment.Workloads.Select(workload => workload.Id).ToHashSet(StringComparer.Ordinal);
        var currentStored = stored.Where(row => declaredWorkloadIds.Contains(row.WorkloadId)).ToList();
        return ReseedOmittedAppArmorProfileParameter(
            currentStored, ReseedOmittedUserNamespaceParameter(currentStored, reseeded, logger), logger);
    }

    internal static IReadOnlyDictionary<string, string?> ReseedOmittedAppArmorProfileParameter(
        IReadOnlyList<(string WorkloadId, IReadOnlyDictionary<string, string?> Stored)> storedByWorkloadId,
        IReadOnlyDictionary<string, string?> submitted,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(storedByWorkloadId);
        ArgumentNullException.ThrowIfNull(submitted);
        ArgumentNullException.ThrowIfNull(logger);

        const string key = Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.AppArmorProfileParameterName;
        if (submitted.ContainsKey(key))
        {
            return submitted;
        }

        var values = storedByWorkloadId
            .Select(row => NullIfBlank(row.Stored.GetValueOrDefault(key))?.Trim())
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (values.Count == 0)
        {
            return submitted;
        }

        if (values.Count > 1)
        {
            logger.LogWarning("Not re-seeding {Key}: the deployment's workloads stored different values.", key);
            return submitted;
        }

        LogCarriedForwardInstanceSStored(logger, key);
        return new Dictionary<string, string?>(submitted, StringComparer.Ordinal) { [key] = values[0] };
    }

    internal static IReadOnlyDictionary<string, string?> ReseedOmittedUserNamespaceParameter(
        IReadOnlyList<(string WorkloadId, IReadOnlyDictionary<string, string?> Stored)> storedByWorkloadId,
        IReadOnlyDictionary<string, string?> submitted,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(storedByWorkloadId);
        ArgumentNullException.ThrowIfNull(submitted);
        ArgumentNullException.ThrowIfNull(logger);

        const string key = Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.UserNamespaceParameterName;
        if (submitted.ContainsKey(key))
        {
            return submitted;
        }

        var values = storedByWorkloadId
            .Select(row => NullIfBlank(row.Stored.GetValueOrDefault(key)))
            .Where(value => value is not null)
            .Select(value => bool.TryParse(value, out var on) && on)
            .Distinct()
            .ToList();
        if (values.Count == 0 || (values.Count == 1 && !values[0]))
        {
            return submitted;
        }

        if (values.Count > 1)
        {
            logger.LogWarning("Not re-seeding {Key}: the deployment's workloads stored different values.", key);
            return submitted;
        }

        LogCarriedForwardTrueInstanceS(logger, key);
        return new Dictionary<string, string?>(submitted, StringComparer.Ordinal) { [key] = "true" };
    }

    internal static bool DeploymentRequiresApproval(Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment)
    {
        if (deployment is null)
        {
            return false;
        }

        foreach (var workload in deployment.Workloads)
        {
            if (Reeve.Infrastructure.Workloads.Consent.WorkloadConsentGate.RequiresApproval(workload))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool DeploymentRequiresApproval(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment,
        IReadOnlyDictionary<string, string?>? operatorParameters,
        Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor provider)
    {
        var operatorValues = operatorParameters ?? EmptyDeploymentParameters;
        return DeploymentRequiresApproval(deployment, _ => operatorValues, provider);
    }

    internal static bool EffectiveDeploymentRequiresApproval(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> effectiveParametersByWorkload,
        Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor provider)
        => DeploymentRequiresApproval(
            deployment,
            workloadId => effectiveParametersByWorkload.GetValueOrDefault(workloadId) ?? EmptyDeploymentParameters,
            provider);

    private static bool DeploymentRequiresApproval(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment,
        Func<string, IReadOnlyDictionary<string, string?>> parametersFor,
        Reeve.Workloads.Abstractions.Providers.WorkloadProviderDescriptor provider)
    {
        if (deployment is null)
        {
            return false;
        }

        foreach (var workload in deployment.Workloads)
        {
            var resolved = Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolver.Resolve(
                workload, parametersFor(workload.Id), provider);

            if (Reeve.Infrastructure.Workloads.Consent.WorkloadConsentGate.RequiresApproval(workload, resolved))
            {
                return true;
            }
        }

        return false;
    }

    internal const string WorkloadParameterValueInvalidReason = "workload_parameter_value_invalid";

    internal const string BlockDeclarationRefusedReason = Catalogue.NativePluginRefusals.BlockDeclarationRefused;

    internal const string ComponentImageRefusal = "image.component is not accepted; pin the image with image.ref and image.digest.";

    internal static bool DeclaresComponentImage(Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment)
    {
        if (deployment is null)
        {
            return false;
        }

        foreach (var workload in deployment.Workloads)
        {
            if (!string.IsNullOrEmpty(workload.Image?.Component))
            {
                return true;
            }
        }

        return false;
    }

    internal static WorkloadApprovalGateResult EvaluateWorkloadApprovalGate(
        bool deploymentRequiresApproval, bool callerHoldsApprove, bool consentAcknowledged, bool isAutoUpdate = false,
        bool consentCoveredByPriorInstall = false)
    {
        if (!deploymentRequiresApproval)
        {
            return WorkloadApprovalGateResult.Allowed;
        }

        if (isAutoUpdate)
        {
            return WorkloadApprovalGateResult.Allowed;
        }

        if (!callerHoldsApprove)
        {
            return WorkloadApprovalGateResult.MissingApprovePermission;
        }

        if (!consentAcknowledged && !consentCoveredByPriorInstall)
        {
            return WorkloadApprovalGateResult.MissingAcknowledgement;
        }

        return WorkloadApprovalGateResult.Allowed;
    }

    private async Task<bool> IsConsentCoveredByPriorInstallAsync(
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
        return ConsentCoveredByPriorInstall(recordedProfile, candidate);
    }

    internal static bool ConsentCoveredByPriorInstall(
        Reeve.Domain.Workloads.ConsentedDeploymentProfile? recorded,
        Reeve.Domain.Workloads.ConsentedDeploymentProfile candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (recorded is null)
        {
            return false;
        }

        foreach (var (workloadId, desired) in candidate.Workloads)
        {
            if (!recorded.Workloads.TryGetValue(workloadId, out var consented))
            {
                return false;
            }

            if (!consented.Covers(desired, out _))
            {
                return false;
            }

            if (desired.NetworkMode == Reeve.Workloads.Abstractions.Contracts.WorkloadNetworkMode.OperatorNetwork
                && !AttachmentNamesConsented(recorded, candidate, workloadId))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AttachmentNamesConsented(
        Reeve.Domain.Workloads.ConsentedDeploymentProfile recorded,
        Reeve.Domain.Workloads.ConsentedDeploymentProfile candidate,
        string workloadId)
        => recorded.AttachmentNames.GetValueOrDefault(workloadId) is { } consented
            && consented.SequenceEqual(candidate.AttachmentNames.GetValueOrDefault(workloadId) ?? [], StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, string?> FilterDeploymentParametersForWorkload(
        Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest workload,
        IReadOnlyDictionary<string, string?> allParameters,
        IReadOnlySet<string>? ambiguousExistingClaimKeys = null)
        => Reeve.Workloads.Domain.DesiredSpec.WorkloadDeploymentParameterScope.ForWorkload(
            workload, allParameters, ambiguousExistingClaimKeys);

    internal static IReadOnlyDictionary<string, string?> UnmaskRetainedSecretsForWorkload(
        Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest workload,
        IReadOnlyDictionary<string, string?> stored,
        IReadOnlyDictionary<string, string?> incoming)
    {
        ArgumentNullException.ThrowIfNull(workload);

        return Reeve.Workloads.Core.WorkloadParameterMaskPolicy.RetainMaskedValues(stored, incoming);
    }

    internal static IReadOnlyDictionary<string, string?> PrepareDeploymentParametersForWorkload(
        Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest workload,
        IReadOnlyDictionary<string, string?> submitted,
        IReadOnlyDictionary<string, string?> prior,
        IReadOnlySet<string>? ambiguousExistingClaimKeys = null) =>
        UnmaskRetainedSecretsForWorkload(workload, prior,
            FilterDeploymentParametersForWorkload(workload, submitted,
                ambiguousExistingClaimKeys ?? new HashSet<string>(StringComparer.Ordinal)));

    private async Task AuditWorkloadBindingChangesAsync(Guid actorUserId, Guid pluginInstanceId,
        IReadOnlyList<WorkloadSecretBindingPolicy.WorkloadChange> changes, CancellationToken cancellationToken)
    {
        foreach (var change in changes)
        {
            if (change.Change.PreviousReference is { } previous)
            {
                await auditWriter.WriteAsync(new AuditEntry(actorUserId, "secrets.unbind", "PluginInstance", pluginInstanceId,
                    new { workload = change.WorkloadId, field = change.Change.Field, reference = previous }), cancellationToken).ConfigureAwait(false);
            }
            if (change.Change.CurrentReference is { } current)
            {
                await auditWriter.WriteAsync(new AuditEntry(actorUserId, "secrets.bind", "PluginInstance", pluginInstanceId,
                    new { workload = change.WorkloadId, field = change.Change.Field, reference = current }), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static IReadOnlySet<string> AmbiguousExistingClaimKeys(Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment)
        => Reeve.Workloads.Domain.DesiredSpec.WorkloadDeploymentParameterScope.AmbiguousExistingClaimKeys(deployment);

    internal static IReadOnlyDictionary<string, string?> FilterAmbiguousRestoreBindings(
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        IReadOnlyDictionary<string, string?> submitted)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        ArgumentNullException.ThrowIfNull(submitted);
        var ambiguousKeys = AmbiguousExistingClaimKeys(deployment);
        if (ambiguousKeys.Count == 0)
            return submitted;

        return submitted.Where(pair => !ambiguousKeys.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    internal static async Task<IReadOnlySet<string>> ApplyDeploymentParametersAsync(
        Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
        Reeve.Workloads.Abstractions.IWorkloadLifecycleService workloadLifecycle,
        Guid pluginInstanceId,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest deployment,
        IReadOnlyDictionary<string, string?> submittedParameters,
        IReadOnlyDictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters> candidates,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        var successfulWorkloads = new HashSet<string>(StringComparer.Ordinal);

        IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance> rows;
        Dictionary<string, Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest> manifestByWorkloadId;
        try
        {
            rows = await workloadInstanceRepository
                .ListByPluginInstanceAsync(pluginInstanceId, CancellationToken.None)
                .ConfigureAwait(false);
            if (rows.Count == 0)
            {
                return successfulWorkloads;
            }

            manifestByWorkloadId = deployment.Workloads
                .Where(w => !string.IsNullOrEmpty(w.Id))
                .GroupBy(w => w.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Reading/filtering deployment workloads for plugin instance {PluginInstanceId} failed (best-effort) — the install already committed; workloads stay PendingConfiguration and can be reconfigured later.",
                pluginInstanceId);
            return successfulWorkloads;
        }

        foreach (var row in rows)
        {
            if (!manifestByWorkloadId.TryGetValue(row.WorkloadId, out var workload))
            {
                continue;
            }

            var candidate = candidates.GetValueOrDefault(row.WorkloadId);
            var ambiguousExistingClaimKeys = AmbiguousExistingClaimKeys(deployment);
            var workloadAmbiguous = workload.Volumes.Any(volume =>
                ambiguousExistingClaimKeys.Contains($"existingClaim.{volume.Id}")
                && submittedParameters.TryGetValue($"existingClaim.{volume.Id}", out var proposed)
                && !string.IsNullOrWhiteSpace(proposed));
            if (workloadAmbiguous)
            {
                logger.LogWarning(
                    "Refusing the restore (existingClaim) binding for workload '{WorkloadId}' (plugin instance {PluginInstanceId}): its volume id is shared by another workload, so a single existingClaim key cannot be disambiguated (fail-closed). The workload installs WITHOUT restoring.",
                    row.WorkloadId, pluginInstanceId);
            }

            if (candidate is null)
            {
                logger.LogWarning("No prevalidated parameter candidate exists for workload instance {WorkloadInstanceId}; refusing the post-commit parameter write.", row.Id);
                continue;
            }
            IReadOnlyDictionary<string, string?> forWorkload = PrepareDeploymentParametersForWorkload(
                workload, submittedParameters, row.GetResolvedParameters(), ambiguousExistingClaimKeys);

            var hasRestoreBinding = forWorkload.Any(kv =>
                kv.Key.StartsWith("existingClaim.", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(kv.Value));

            var setParametersSucceeded = false;
            try
            {
                await SetParametersRetryingLostRaceAsync(workloadInstanceRepository, workloadLifecycle, row.Id,
                    fresh => PrepareDeploymentParametersForWorkload(workload, submittedParameters, fresh.GetResolvedParameters(), ambiguousExistingClaimKeys)).ConfigureAwait(false);
                setParametersSucceeded = true;
                successfulWorkloads.Add(row.WorkloadId);
            }
            catch (Exception ex)
            {
                if (hasRestoreBinding)
                {
                    logger.LogError(ex,
                        "RESTORE-binding (existingClaim) failed for workload instance {WorkloadInstanceId} (workload '{WorkloadId}', plugin instance {PluginInstanceId}) — parking it PendingConfiguration (NOT deploying a fresh empty PVC; the operator chose to restore). Re-supply the restore, or install without restoring.",
                        row.Id, row.WorkloadId, pluginInstanceId);
                    await ParkWorkloadForFailedRestoreAsync(workloadInstanceRepository, row.Id, ex, logger).ConfigureAwait(false);
                }
                else
                {
                    logger.LogWarning(ex,
                        "Applying install-time deployment parameters to workload instance {WorkloadInstanceId} (workload '{WorkloadId}', plugin instance {PluginInstanceId}) failed (best-effort) — unresolved required values remain configurable, while optional-only workloads continue with defaults.",
                        row.Id, row.WorkloadId, pluginInstanceId);
                }
            }

            if (workloadAmbiguous && setParametersSucceeded)
            {
                await StampAmbiguousRestoreRefusedNoteAsync(workloadInstanceRepository, row.Id, logger).ConfigureAwait(false);
            }
        }
        return successfulWorkloads;
    }

    private static Task<bool> SetParametersRetryingLostRaceAsync(
        Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
        Reeve.Workloads.Abstractions.IWorkloadLifecycleService workloadLifecycle,
        Guid workloadInstanceId,
        Func<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance, IReadOnlyDictionary<string, string?>> parametersForRow)
        => Reeve.Infrastructure.Workloads.WorkloadInstanceWriteRetry.ExecuteAsync(
            workloadInstanceRepository,
            [workloadInstanceId],
            async () =>
            {
                var fresh = await workloadInstanceRepository.GetByIdAsync(workloadInstanceId, CancellationToken.None).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Workload instance {workloadInstanceId} disappeared before parameters could be applied.");
                await workloadLifecycle.SetParametersAsync(workloadInstanceId, parametersForRow(fresh), CancellationToken.None).ConfigureAwait(false);
                return true;
            },
            CancellationToken.None);

    private static async Task ParkWorkloadForFailedRestoreAsync(
        Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
        Guid workloadInstanceId,
        Exception cause,
        ILogger logger)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;

            const int maxAttempts = 3;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    var persisted = await workloadInstanceRepository
                        .TrySetRestoreBindingUnresolvedAsync(workloadInstanceId, now, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (persisted)
                    {
                        break;
                    }

                    return;
                }
                catch (Exception ex) when (attempt < maxAttempts)
                {
                    logger.LogWarning(ex,
                        "Attempt {Attempt}/{MaxAttempts} to durably persist the RestoreBindingUnresolved hold for workload " +
                        "instance {WorkloadInstanceId} faulted transiently — retrying.",
                        attempt, maxAttempts, workloadInstanceId);
                }
            }

            try
            {
                var row = await workloadInstanceRepository.ReloadAsync(workloadInstanceId, CancellationToken.None).ConfigureAwait(false);
                if (row is null)
                {
                    return;
                }

                var message = $"Restore (existingClaim) could not be applied: {cause.Message} — the instance is held and " +
                    "will NOT deploy a fresh empty volume. Uninstall and reinstall to restore (or install without restoring); " +
                    "a restore binding cannot be re-supplied.";
                if (message.Length > Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance.MaxStateMessageLength)
                {
                    message = message[..Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance.MaxStateMessageLength];
                }

                row.SetRestoreBindingUnresolved(true, now);

                if (row.State == Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstanceState.PendingConfiguration
                    || Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstanceStateMachine.IsValidTransition(
                        row.State, Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstanceState.PendingConfiguration))
                {
                    row.TransitionTo(
                        Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstanceState.PendingConfiguration,
                        Reeve.Workloads.Abstractions.Domain.Entities.WorkloadStateReason.ConfigRequired,
                        message,
                        now);
                }

                await workloadInstanceRepository.UpdateAsync(row, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Could not stamp the cosmetic ConfigRequired reason on workload instance {WorkloadInstanceId} after a " +
                    "failed restore (best-effort) — the durable RestoreBindingUnresolved flag is already persisted.",
                    workloadInstanceId);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Could not park workload instance {WorkloadInstanceId} for a failed restore (best-effort) — the durable RestoreBindingUnresolved flag is the intended hold.",
                workloadInstanceId);
        }
    }

    private static async Task StampAmbiguousRestoreRefusedNoteAsync(
        Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
        Guid workloadInstanceId,
        ILogger logger)
    {
        try
        {
            var row = await workloadInstanceRepository.GetByIdAsync(workloadInstanceId, CancellationToken.None).ConfigureAwait(false);
            if (row is null)
            {
                return;
            }

            const string note = "Restore (existingClaim) was refused: this volume id is shared by more than one " +
                "workload, so a single restore binding cannot be disambiguated — the workload installed WITHOUT " +
                "restoring (fresh volume).";

            row.TransitionTo(row.State, row.StateReason, note, DateTimeOffset.UtcNow);
            await workloadInstanceRepository.UpdateAsync(row, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Could not surface the ambiguous-restore refusal on workload instance {WorkloadInstanceId} (best-effort) — the refusal is still logged.",
                workloadInstanceId);
        }
    }

    internal static async Task<NativeHotLoadResult> HotLoadNativeInstanceAsync(
        IPluginInstanceManager pluginInstanceManager,
        Guid? instanceId,
        bool isEnabled,
        string targetVersion,
        Runtime.ActivationCall? registration,
        ILogger logger,
        CancellationToken cancellationToken,
        bool inSafeMode = false,
        bool stopping = false)
    {
        var load = await LoadNativeInstanceAsync(
            pluginInstanceManager, instanceId, isEnabled, targetVersion, registration, logger, inSafeMode, cancellationToken);
        return ClassifyNativeInstance(
            pluginInstanceManager, instanceId, targetVersion, load,
            new NativeActivationTail(registration), logger, stopping);
    }

    private static async Task<Runtime.ActivationCall?> LoadNativeInstanceAsync(
        IPluginInstanceManager pluginInstanceManager,
        Guid? instanceId,
        bool isEnabled,
        string targetVersion,
        Runtime.ActivationCall? registration,
        ILogger logger,
        bool inSafeMode,
        CancellationToken cancellationToken)
    {
        if (!isEnabled || instanceId is not { } id)
            return null;

        var running = pluginInstanceManager.IsInstanceRunning(id);
        var subject = new Runtime.FaultSubject.Instance(id);
        if (inSafeMode)
            return new Runtime.ActivationCall(
                running ? Runtime.CallKind.Reload : Runtime.CallKind.Start, subject, new Runtime.CallResult.SkippedSafeMode());
        if (running)
            return new Runtime.ActivationCall(
                Runtime.CallKind.Reload, subject, await pluginInstanceManager.ReloadPluginInstanceWithResultAsync(id, cancellationToken));
        return (await Runtime.ActivationStart.StartAtTargetAsync(
            pluginInstanceManager, id, RegisteredTypeOf(registration), targetVersion, Runtime.ActivationStart.TargetOwnedByCaller, logger, cancellationToken)).Call;
    }

    private static NativeHotLoadResult ClassifyNativeInstance(
        IPluginInstanceManager pluginInstanceManager,
        Guid? instanceId,
        string targetVersion,
        Runtime.ActivationCall? load,
        NativeActivationTail tail,
        ILogger logger,
        bool stopping)
    {
        var reloadFailed = load is
        {
            Kind: Runtime.CallKind.Reload,
            Result: not (Runtime.CallResult.Ok or Runtime.CallResult.SkippedSafeMode or Runtime.CallResult.NotStarted),
        };

        Runtime.ActivationCall[] calls = [.. new[] { tail.Registration, load }.OfType<Runtime.ActivationCall>()];
        var outcome = Runtime.ActivationOutcome.Ran(targetVersion, calls, hostFailure: null, stopping);
        var (remedy, reason, refusedCall) = Runtime.ActivationRemedyFunction.Classify(outcome, tail.PartsAfterRestart);

        var loggedInstance = instanceId?.ToString() ?? "(no instance)";
        if (remedy == Runtime.ActivationRemedy.UpgradeHost)
        {
            logger.LogError(
                "Plugin install: native instance {InstanceId} was updated but cannot load on this backend — {Reason} A restart will not change this.",
                loggedInstance, LogValue.Safe(reason));
        }
        else if (refusedCall is { } refused)
        {
            logger.LogWarning(
                "Plugin install: native instance {InstanceId} had its {Step} refused ({Reason}); the replica repeats the refusal until the artifact changes or the backend restarts.",
                loggedInstance, refused.Kind.ToString().ToLowerInvariant(), LogValue.Safe(reason));
        }
        else if (remedy == Runtime.ActivationRemedy.None && outcome.Verdict == Runtime.ActivationVerdict.Failed)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                var loggedReason = LogValue.Safe(outcome.Reason);
                LogPluginInstallNativePluginRegistered(logger, targetVersion, loggedInstance, loggedReason);
            }
        }
        else if (remedy == Runtime.ActivationRemedy.Restart && outcome.Verdict == Runtime.ActivationVerdict.Succeeded)
        {
            logger.LogWarning(
                "Plugin install: native instance {InstanceId} is registered at {Version} but needs a restart: {Reason}",
                loggedInstance, targetVersion, LogValue.Safe(reason));
        }
        else if (remedy == Runtime.ActivationRemedy.Restart)
        {
            logger.LogWarning(
                "Plugin install: native instance {InstanceId} is not running version {Version} ({Reason}); a restart is required.",
                loggedInstance, targetVersion, LogValue.Safe(reason));
        }

        if (instanceId is { } badged)
        {
            var loadFellShort = load?.Result switch
            {
                null or Runtime.CallResult.SkippedSafeMode or Runtime.CallResult.NotApplicable
                    or Runtime.CallResult.NotStarted => false,
                Runtime.CallResult.Ok ok => ok.Version != targetVersion,
                _ => true,
            };
            var badgeReason = remedy switch
            {
                Runtime.ActivationRemedy.Restart when outcome.Verdict == Runtime.ActivationVerdict.Succeeded => reason,
                Runtime.ActivationRemedy.Restart when loadFellShort =>
                    "Native plugin updated but could not be loaded without a service restart.",
                Runtime.ActivationRemedy.Restart =>
                    "Native plugin updated, but its type could not be registered without a service restart.",
                _ => reason,
            };
            MarkRemedy(pluginInstanceManager, badged, remedy, badgeReason);
        }

        return new NativeHotLoadResult(remedy, reason, reloadFailed);
    }

    private static string RegisteredTypeOf(Runtime.ActivationCall? registration) =>
        registration?.Subject is Runtime.FaultSubject.Registration { PluginTypeId: var pluginTypeId } ? pluginTypeId : "(unregistered type)";

    internal static async Task<NativeHotLoadResult> HotLoadNativeInstancesAsync(
        IPluginInstanceManager pluginInstanceManager,
        IEnumerable<Guid> typeInstanceIds,
        IEnumerable<Guid> enabledInstanceIds,
        string pluginTypeId,
        string targetVersion,
        Runtime.ActivationCall? registration,
        ILogger logger,
        CancellationToken cancellationToken,
        bool inSafeMode = false,
        bool stopping = false,
        Func<IReadOnlyList<Runtime.ActivationCall>, Task<NativeActivationTail>>? afterLoads = null)
    {
        var running = pluginInstanceManager.GetRunningInstanceIds(pluginTypeId).ToHashSet();
        var enabled = enabledInstanceIds.ToHashSet();
        var instances = typeInstanceIds.Concat(running).Distinct().ToArray();

        var loads = new List<(Guid Id, Runtime.ActivationCall? Load)>(instances.Length);
        foreach (var id in instances)
        {
            loads.Add((id, await LoadNativeInstanceAsync(
                pluginInstanceManager, id, enabled.Contains(id) || running.Contains(id), targetVersion, registration,
                logger, inSafeMode, cancellationToken)));
        }

        var tail = afterLoads is null
            ? new NativeActivationTail(registration)
            : await afterLoads([.. loads.Select(load => load.Load).OfType<Runtime.ActivationCall>()]);
        if (instances.Length == 0)
            return ClassifyNativeInstance(pluginInstanceManager, null, targetVersion, null, tail, logger, stopping);

        var results = loads
            .Select(load => ClassifyNativeInstance(pluginInstanceManager, load.Id, targetVersion, load.Load, tail, logger, stopping))
            .ToList();

        var worst = results.OrderByDescending(result => RemedyRank(result.Remedy)).First();
        return worst with { ReloadFailed = results.Any(result => result.ReloadFailed) };
    }

    private static int RemedyRank(Runtime.ActivationRemedy remedy) => remedy switch
    {
        Runtime.ActivationRemedy.UpgradeHost => 3,
        Runtime.ActivationRemedy.ReplaceArtifact => 2,
        Runtime.ActivationRemedy.Restart => 1,
        _ => 0,
    };

    private const int MaxPermissionEntries = 64;

    private static readonly TimeSpan InstallLockPollInterval = TimeSpan.FromMilliseconds(250);
    private const int MaxInstallIdentityRekeys = 3;

    private const string UnresolvedIdentityKeyPart = "*unresolved*";

    private readonly PluginsOptions options = pluginsOptions.Value;

    public async Task<IReadOnlyCollection<PluginRepositoryDto>> ListRepositoriesAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var repos = await db.PluginRepositories
            .AsNoTracking()
            .OrderBy(r => r.DisplayName)
            .ToListAsync(cancellationToken);

        var trustedKeys = await trustedKeysSource.ReadAsync(cancellationToken);

        return repos.Select(r => MapRepoToDto(r, trustedKeys)).ToArray();
    }

    public async Task<PluginRepositoryDto> AddRepositoryAsync(Guid actorUserId, AddPluginRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Adding a plugin repository is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        ArgumentNullException.ThrowIfNull(request);

        var provider = ParseProvider(request.Provider);
        if (provider == PluginRepositoryProvider.Oci)
            ValidateOciReference(request.Slug);
        else if (provider == PluginRepositoryProvider.GitLab)
            ValidateGitLabSlug(request.Slug);
        else
            ValidateSlug(request.Slug);

        var existing = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Slug == request.Slug, cancellationToken);
        if (existing != null)
            throw new ArgumentException($"A plugin repository with slug '{request.Slug}' already exists.");

        if (request.CredentialId is Guid credentialId)
        {
            if (!await db.RepositoryCredentials.AnyAsync(c => c.Id == credentialId, cancellationToken))
                throw new ArgumentException($"Repository credential '{credentialId}' does not exist.");
        }

        var repo = new PluginRepository(
            Guid.NewGuid(),
            request.Slug,
            string.IsNullOrWhiteSpace(request.DisplayName) ? request.Slug : request.DisplayName,
            request.Description,
            true,
            provider,
            actorUserId,
            clock.UtcNow,
            request.CredentialId);

        db.PluginRepositories.Add(repo);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.repository.added", "PluginRepository", repo.Id, new { repo.Slug, repo.DisplayName }),
            cancellationToken);

        return MapRepoToDto(repo, await trustedKeysSource.ReadAsync(cancellationToken));
    }

    public async Task DeleteRepositoryAsync(Guid actorUserId, Guid repositoryId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var repo = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);
        if (repo == null) return;
        if (repo.OwnerIndexId is null)
            capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Removing a plugin repository is refused.");
        indexesConfig.EnsureNotOwnedByDeclared(repo.OwnerIndexId);

        if (await activeUpdates.ForRepositoryAsync(repositoryId, cancellationToken) is { } intentId)
        {
            throw PluginUpdateInProgressException.ForRepository(repositoryId, intentId);
        }

        await RetiredAutoUpdateSubscriptions.AuditWithRemovalAsync(db, repo, actorUserId, clock.UtcNow, cancellationToken);
        db.PluginRepositories.Remove(repo);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.repository.removed", "PluginRepository", repo.Id, new { repo.Slug }),
            cancellationToken);
    }

    public async Task SyncRepositoryAsync(Guid actorUserId, Guid repositoryId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var ownerIndexId = await db.PluginRepositories
            .Where(r => r.Id == repositoryId)
            .Select(r => new { r.OwnerIndexId })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new PluginInstallFailedException("repository_not_found", $"Plugin repository '{repositoryId}' was not found.");
        if (ownerIndexId.OwnerIndexId is null)
            capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Syncing a plugin repository is refused.");

        await SyncWithLockAsync(repositoryId, actorUserId, cancellationToken, waitForLock: true);
    }

    public async Task SyncRepositorySystemAsync(Guid repositoryId, CancellationToken cancellationToken = default)
    {
        var exists = await db.PluginRepositories.AnyAsync(r => r.Id == repositoryId, cancellationToken);
        if (!exists)
            throw new PluginInstallFailedException("repository_not_found", $"Plugin repository '{repositoryId}' was not found.");

        await SyncWithLockAsync(repositoryId, null, cancellationToken);
    }

    public async Task SyncWithLockAsync(Guid repositoryId, Guid? actorUserId, CancellationToken cancellationToken, bool waitForLock = false)
    {
        var lockKey = $"plugin-repo-sync:{repositoryId}";
        IClusterMutex? handle = null;
        try
        {
            handle = await lockProvider.TryAcquireAsync(lockKey, cancellationToken);
            var logged = false;
            while (handle == null && waitForLock)
            {
                if (replicaPhase.Current != Reeve.Cluster.ReplicaPhase.Serving)
                {
                    throw new PluginInstallFailedException(
                        PluginInstallFailedException.ReplicaNotServingReason,
                        "This replica is draining or fenced and cannot sync now. Try again.");
                }

                if (!logged)
                {
                    LogPluginSyncLockHeldWaiting(logger, lockKey);
                    logged = true;
                }

                await Task.Delay(InstallLockPollInterval, time, cancellationToken);
                handle = await lockProvider.TryAcquireAsync(lockKey, cancellationToken);
            }

            if (handle == null)
            {
                LogPluginSyncLockHeldSkipping(logger, lockKey);
                return;
            }

            await SyncInternalAsync(repositoryId, actorUserId, cancellationToken, handle.Lost);
            if (handle.Lost.IsCancellationRequested)
            {
                LogPluginSyncLostNextTrigger(logger, lockKey);
                if (waitForLock) PluginOperationAbandonedException.ThrowIfLost("saving the sync", handle.Lost);
                return;
            }

            await ProcessAutoUpdateSubscriptionsAsync(repositoryId, cancellationToken, handle.Lost);
        }
        finally
        {
            if (handle != null)
            {
                await handle.DisposeAsync();
            }
        }
    }

    public async Task ProcessAutoUpdateSubscriptionsAsync(
        Guid repositoryId, CancellationToken cancellationToken, CancellationToken syncLockLost = default)
    {
        var subscriptions = await db.PluginAutoUpdateSubscriptions
            .Where(s => s.RepositoryId == repositoryId && s.Mode != PluginAutoUpdateMode.None)
            .ToListAsync(cancellationToken);
        if (subscriptions.Count == 0) return;

        var releases = await db.PluginRepositoryReleases
            .AsNoTracking()
            .Where(r => r.RepositoryId == repositoryId && !r.IsYanked)
            .ToListAsync(cancellationToken);
        if (releases.Count == 0) return;

        var versionsByRelease = releases.ToDictionary(r => r.Version, r => r, StringComparer.OrdinalIgnoreCase);

        var installations = await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken);
        var rollouts = new AutoUpdateRolloutLedger(activeUpdates, auditWriter, logger, clock, options.AutoUpdateMaxAttempts);
        HostBuildSplit? hostBuildSplit = null;
        var hostBuildsRead = false;
        string? fleetRefusal = null;
        var fleetRead = false;

        foreach (var sub in subscriptions)
        {
            if (syncLockLost.IsCancellationRequested)
            {
                logger.LogInformation("Plugin auto-update: the sync lock was lost; the remaining subscriptions wait for the next pass.");
                break;
            }

            sub.RecordCheck(clock.UtcNow);

            var baseline = AutoUpdateMatcher.Higher(
                sub.BaselineVersion,
                PluginInstallationPrecedence.Pick(installations, sub.PluginTypeId)?.InstalledVersion);

            if (!await TryBookRolloutAsync(sub, () => rollouts.SettleAsync(sub, baseline, cancellationToken), cancellationToken)) continue;

            if (sub.PendingApprovalVersion is { } supersededPark
                && !AutoUpdateMatcher.Permits(sub.Mode, baseline, supersededPark))
            {
                sub.ClearPendingApproval();
                await auditWriter.WriteAsync(new AuditEntry(null, "plugin.autoupdate.park_superseded",
                    "PluginAutoUpdateSubscription", sub.Id,
                    new { sub.PluginTypeId, parkedVersion = supersededPark, baselineVersion = baseline }),
                    cancellationToken);
            }

            var pick = AutoUpdateHostGate.Pick(sub.Mode, baseline, releases, sub.PluginTypeId, hostRuntime, compatibilityEnforcer);
            await ReconcileHostHoldAsync(sub, pick, cancellationToken);

            var candidate = pick.Candidate;
            if (candidate == null) continue;

            if (!await TryBookRolloutAsync(sub, () => rollouts.AdmitCandidateAsync(sub, candidate, cancellationToken), cancellationToken)) continue;

            var release = versionsByRelease[candidate];
            var attemptStartedUtc = clock.UtcNow;
            var carried = UnsavedWork.Mark(db);
            try
            {
                if (!hostBuildsRead)
                {
                    hostBuildSplit = await hostBuilds.FindSplitAsync(cancellationToken);
                    hostBuildsRead = true;
                }

                if (hostBuildSplit is not null)
                {
                    LogPluginAutoUpdateSubscriptionWaitingForHostBuild(logger, sub.Id, candidate, hostBuildSplit.Description);
                    continue;
                }

                if (!fleetRead)
                {
                    rollFleet.TryRefuse(out fleetRefusal);
                    fleetRead = true;
                }

                if (fleetRefusal is not null && ParseManifest(release.ManifestJson, logger).Deployment is not null)
                {
                    LogPluginAutoUpdateSubscriptionSkipping(logger, sub.Id, candidate, fleetRefusal);
                    continue;
                }

                if (await activeUpdates.ForTypeAsync(sub.PluginTypeId, cancellationToken) is { } rolling
                    && !string.Equals(rolling.ToVersion, candidate, StringComparison.Ordinal))
                {
                    if (rolling.IsProgressing(clock.UtcNow))
                    {
                        LogPluginAutoUpdateSubscriptionWaitingForRollingUpdate(logger, sub.Id, rolling.ToVersion, candidate);
                    }
                    else
                    {
                        await rollouts.ReportStalledAsync(sub, candidate, rolling, cancellationToken);
                    }

                    continue;
                }

                var parkPrevious  = await BuildPreviousSnapshotAsync(repositoryId, sub.PluginTypeId, candidate, cancellationToken);
                var parkCandidate = await BuildCandidateSnapshotForVersionAsync(
                    repositoryId, candidate, cancellationToken,
                    parkPrevious?.SignatureStatus == SignatureStatus.Verified ? parkPrevious.VerifyingPublicKeyEd25519 : null);
                var parkAnomalies = parkCandidate is null
                    ? new List<PluginUpdateAnomaly>()
                    : PluginUpdateAnomalyDetector.Detect(parkPrevious, parkCandidate).ToList();
                parkAnomalies.AddRange(await SourceChangeAnomaliesAsync(repositoryId, sub.PluginTypeId, cancellationToken));

                var priorGrant = Reeve.Domain.Entities.DeploymentGrantPrecedence.ForSource(
                    await db.PluginGrants.AsNoTracking()
                        .Where(g => g.RepositoryId == repositoryId).ToListAsync(cancellationToken),
                    repositoryId, sub.PluginTypeId);
                var installedReleaseGrant = priorGrant?.GrantOfInstalledRelease();
                var installation = PluginInstallationPrecedence.Pick(installations, sub.PluginTypeId);
                var candidatePermissions = await RequestedPermissionsForVersionAsync(repositoryId, candidate, cancellationToken);
                var installedPermissions = await AutoUpdateHostChange.InstalledRequestAsync(db, installation, logger, cancellationToken);
                IReadOnlyCollection<string> carriedDeviceTypes = installedReleaseGrant?.DeviceTypes ?? [];
                if (candidatePermissions is not null)
                {
                    if (AutoUpdateApprovedGrant.UnattendedDeviceTypes(carriedDeviceTypes, installedPermissions, candidatePermissions) is { } kept)
                        carriedDeviceTypes = kept;
                    else
                        parkAnomalies.Add(AutoUpdateApprovedGrant.DeviceTypesNeedChoice(installedPermissions, candidatePermissions));
                }

                var request = new InstallPluginFromRepositoryRequest(
                    Version: candidate,
                    DisplayName: sub.PluginTypeId,
                    IsEnabled: false,
                    GrantedPermissions: installedReleaseGrant?.Codes.ToList() ?? new List<string>(),
                    GrantedDeviceTypes: carriedDeviceTypes.ToList(),
                    GrantedHosts: installedReleaseGrant?.Hosts.ToList() ?? new List<string>(),
                    InstanceId: (await OldestInstanceAsync(db, sub.PluginTypeId, cancellationToken))?.Id);

                var requiredMissingForCandidate = candidatePermissions is null
                    ? Array.Empty<string>()
                    : MissingRequiredCodes(candidatePermissions, DeriveEffectiveGrant(
                        candidatePermissions, request.GrantedPermissions, request.GrantedDeviceTypes, request.GrantedHosts).Codes);
                if (requiredMissingForCandidate.Count > 0)
                    parkAnomalies.Add(new PluginUpdateAnomaly(
                        PluginRequiredPermissionsMissingException.RequiredPermissionsMissingReason, PluginAnomalySeverity.Warning,
                        null, string.Join(",", requiredMissingForCandidate)));

                if (candidatePermissions is not null
                    && AutoUpdateHostChange.Judge(
                        sub.PluginTypeId, installedPermissions, request.GrantedHosts ?? [],
                        candidatePermissions.Hosts, logger) is { } hostsChanged)
                    parkAnomalies.Add(hostsChanged);

                var sameVersion = string.Equals(sub.PendingApprovalVersion, candidate, StringComparison.Ordinal);
                var holdJson = sameVersion
                    ? AutoUpdateParkAnomalies.Refresh(sub.PendingApprovalAnomaliesJson, parkAnomalies)
                    : parkAnomalies.Count > 0 ? AutoUpdateParkAnomalies.Serialize(parkAnomalies) : null;
                if (holdJson is not null)
                {
                    sub.SetPendingApproval(candidate, holdJson,
                        sameVersion ? sub.PendingApprovalDetectedUtc ?? clock.UtcNow : clock.UtcNow);
                    sub.RecordCheck(clock.UtcNow);

                    var anomalyCodes = AutoUpdateParkAnomalies.Codes(holdJson);
                    object blocked = requiredMissingForCandidate.Count > 0
                        ? new
                        {
                            sub.PluginTypeId,
                            newVersion = candidate,
                            anomalies = anomalyCodes,
                            reason = PluginRequiredPermissionsMissingException.RequiredPermissionsMissingReason,
                            missing = requiredMissingForCandidate,
                        }
                        : new { sub.PluginTypeId, newVersion = candidate, anomalies = anomalyCodes };
                    await auditWriter.WriteAsync(new AuditEntry(null, "plugin.autoupdate.blocked",
                        "PluginAutoUpdateSubscription", sub.Id, blocked), cancellationToken);
                }

                if (parkAnomalies.Count > 0 || AutoUpdateParkAnomalies.AwaitsOperator(sub, candidate))
                    continue;

                if (sameVersion && AutoUpdateParkAnomalies.Codes(sub.PendingApprovalAnomaliesJson).Contains(WorkloadUpdateRefusedReason))
                    continue;

                if (await ParkedBeforeStagingAsync(sub, release, cancellationToken))
                    continue;

                var priorVersion = PluginInstallationPrecedence.Pick(installations, sub.PluginTypeId)?.InstalledVersion
                    ?? sub.LastAppliedVersion ?? sub.BaselineVersion;
                var installed = await InstallWithLockAsync(
                    actorUserId: await SystemAdminUserResolver.ResolveAsync(db, cancellationToken),
                    repositoryId: repositoryId,
                    request: request,
                    isAutoUpdate: true,
                    cancellationToken: cancellationToken);

                await rollouts.RecordInstallReturnedAsync(sub, candidate, priorVersion, attemptStartedUtc, installed, cancellationToken);

                await db.SaveChangesAsync(cancellationToken);
            }
            catch (PluginOperationAbandonedException ex)
            {
                LogPluginAutoUpdateSubscriptionStopped(logger, ex, sub.Id);
                carried.DiscardSince(db);
                await rollouts.AdoptStartedRolloutAsync(sub, candidate, attemptStartedUtc, cancellationToken);
                break;
            }
            catch (PluginInstallFailedException ex) when (ex.Reason == WorkloadUpdateRefusedReason && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Plugin auto-update: subscription {SubId} parked {Version}: the workload update was refused.", sub.Id, candidate);
                carried.DiscardSince(db);
                await rollouts.AdoptStartedRolloutAsync(sub, candidate, attemptStartedUtc, cancellationToken);
                var refusedJson = AutoUpdateParkAnomalies.Serialize(
                    [new PluginUpdateAnomaly(WorkloadUpdateRefusedReason, PluginAnomalySeverity.Critical, null, ex.Message)]);
                sub.SetPendingApproval(candidate, refusedJson, clock.UtcNow);
                await auditWriter.WriteAsync(new AuditEntry(null, "plugin.autoupdate.blocked",
                    "PluginAutoUpdateSubscription", sub.Id,
                    new { sub.PluginTypeId, newVersion = candidate, anomalies = new[] { WorkloadUpdateRefusedReason }, reason = ex.Message }),
                    cancellationToken);
            }
            catch (PluginInstallRequiresConfirmationException ex) when (!cancellationToken.IsCancellationRequested)
            {
                carried.DiscardSince(db);
                var reported = ex.Anomalies.Select(a => new PluginUpdateAnomaly(a.Code, a.Severity, a.Previous, a.Candidate)).ToList();
                var sameVersion = string.Equals(sub.PendingApprovalVersion, candidate, StringComparison.Ordinal);
                var holdJson = sameVersion
                    ? AutoUpdateParkAnomalies.Refresh(sub.PendingApprovalAnomaliesJson, reported)
                    : AutoUpdateParkAnomalies.Serialize(reported);
                if (logger.IsEnabled(LogLevel.Information))
                {
                    var anomalies = string.Join(", ", reported.Select(a => a.Code));
                    LogPluginAutoUpdateSubscriptionParked(logger, sub.Id, candidate, anomalies);
                }
                if (holdJson is not null)
                {
                    sub.SetPendingApproval(candidate, holdJson,
                        sameVersion ? sub.PendingApprovalDetectedUtc ?? clock.UtcNow : clock.UtcNow);
                    await auditWriter.WriteAsync(new AuditEntry(null, "plugin.autoupdate.blocked",
                        "PluginAutoUpdateSubscription", sub.Id,
                        new { sub.PluginTypeId, newVersion = candidate, anomalies = AutoUpdateParkAnomalies.Codes(holdJson) }),
                        cancellationToken);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var reason = ex switch
                {
                    PluginInstallFailedException pife => pife.Reason,
                    Reeve.Application.Workloads.WorkloadProviderSwitchPendingException => Reeve.Application.Workloads.WorkloadProviderSwitchPendingException.ErrorCode,
                    _ => "auto_update_error",
                };
                logger.LogWarning(ex, "Plugin auto-update: subscription {SubId} apply failed ({Reason}).", sub.Id, reason);
                carried.DiscardSince(db);
                await rollouts.AdoptStartedRolloutAsync(sub, candidate, attemptStartedUtc, cancellationToken);

                await auditWriter.WriteAsync(new AuditEntry(
                    null,
                    "plugin.autoupdate.applied",
                    "PluginAutoUpdateSubscription",
                    sub.Id,
                    new
                    {
                        sub.PluginTypeId,
                        attemptedVersion = candidate,
                        success = false,
                        reason,
                    }),
                    cancellationToken);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task ReconcileHostHoldAsync(
        PluginAutoUpdateSubscription sub, AutoUpdateHostPick pick, CancellationToken cancellationToken)
    {
        if (AutoUpdateHostGate.IsHostHold(sub)
            && (pick.Candidate is not null || !string.Equals(sub.PendingApprovalVersion, pick.HeldVersion, StringComparison.Ordinal)))
        {
            var released = sub.PendingApprovalVersion;
            sub.ClearPendingApproval();
            await auditWriter.WriteAsync(new AuditEntry(null, "plugin.autoupdate.park_superseded",
                "PluginAutoUpdateSubscription", sub.Id,
                new { sub.PluginTypeId, parkedVersion = released, newerCandidate = pick.Candidate ?? pick.HeldVersion }),
                cancellationToken);
        }

        if (pick.HeldVersion is not { } held || pick.HeldBy is not { } refusal)
            return;

        if (pick.Candidate is { } compatible)
        {
            LogPluginAutoUpdateSubscriptionTakes(logger, sub.Id, compatible, held, refusal.Detail);
            return;
        }

        if (sub.PendingApprovalVersion is not null)
            return;

        sub.SetPendingApproval(held, AutoUpdateHostGate.HoldAnomaliesJson(refusal.Reason), clock.UtcNow);
        await auditWriter.WriteAsync(new AuditEntry(null, "plugin.autoupdate.blocked",
            "PluginAutoUpdateSubscription", sub.Id,
            new { sub.PluginTypeId, newVersion = held, reason = refusal.Reason, detail = refusal.Detail }),
            cancellationToken);
        logger.LogWarning(
            "Plugin auto-update: subscription {SubId} holds {Version} until the backend is upgraded — {Detail}",
            sub.Id, held, refusal.Detail);
    }

    private async Task<bool> TryBookRolloutAsync(
        PluginAutoUpdateSubscription sub, Func<Task<bool>> step, CancellationToken cancellationToken)
    {
        try
        {
            return await step();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Plugin auto-update: subscription {SubId} could not book its rollout; it is looked at again next pass.", sub.Id);
            return false;
        }
    }

    private static string DescribeEntryRefusal(
        Reeve.Application.Versioning.PluginEntry.Refused refusal, Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime) => refusal.Code switch
    {
        Reeve.Application.Versioning.PluginEntryRefusal.TargetFrameworkUnsupported =>
            $"Plugin requires .NET {refusal.RequiredRuntimeMajor}; this host runs on .NET {hostRuntime.Major}. Upgrade the backend before installing this version.",
        Reeve.Application.Versioning.PluginEntryRefusal.MinBackendVersion =>
            $"Plugin requires backend >= {refusal.RequiredHostVersion}; this host is {hostRuntime.HostVersion}. Upgrade the backend before installing this version.",
        _ => "The plugin manifest cannot be resolved.",
    };

    internal static (string Reason, string Detail)? HostRefusal(
        string manifestJson, string pluginTypeId, string version,
        Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime, Reeve.Application.Versioning.ICompatibilityEnforcer compatibilityEnforcer,
        bool unattended)
    {
        if (Reeve.Application.Versioning.PluginBuildsReader.Read(manifestJson).IsList)
        {
            var judgedBy = unattended && hostRuntime.WarnOnFloor
                ? new Reeve.Application.Versioning.HostRuntimeVersion(hostRuntime.Major, hostRuntime.HostVersion)
                : hostRuntime;
            return Reeve.Application.Versioning.PluginEntryResolver.ResolveManifest(manifestJson, judgedBy).Entry
                is Reeve.Application.Versioning.PluginEntry.Refused { UpgradeHostCures: true } refusal
                ? (refusal.Reason, $"Plugin '{pluginTypeId}' v{version}: {DescribeEntryRefusal(refusal, hostRuntime)}")
                : null;
        }

        var decision = compatibilityEnforcer.Evaluate(
            Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(manifestJson).Compatibility, out var reason);
        return decision == Reeve.Application.Versioning.CompatibilityDecision.Blocked
            || (unattended && decision == Reeve.Application.Versioning.CompatibilityDecision.Warned)
            ? (Reeve.Application.Versioning.PluginEntry.Refused.IncompatibleHostVersion, $"Plugin '{pluginTypeId}' v{version} {reason} Upgrade the backend before installing this version.")
            : null;
    }

    public async Task<IReadOnlyCollection<PluginRepositoryReleaseDto>> ListReleasesAsync(Guid actorUserId, Guid repositoryId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var releases = await db.PluginRepositoryReleases
            .AsNoTracking()
            .Where(r => r.RepositoryId == repositoryId)
            .ToListAsync(cancellationToken);

        return PluginReleaseOrdering.OrderBySemverDesc(releases).Select(MapReleaseToDto).ToArray();
    }

    public Task<InstallPluginFromRepositoryResponse> InstallAsync(
        Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor,
        CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.PluginInstall, caller, "Installing or updating a plugin type is refused.");
        return InstallWithLockAsync(actorUserId, repositoryId, request, isAutoUpdate: false, cancellationToken, caller);
    }

    private async Task<InstallPluginFromRepositoryResponse> InstallWithLockAsync(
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
        await using (var installLock = await AcquireInstallLockAsync(repositoryId, request.Version, isAutoUpdate, cancellationToken))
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

    internal static string InstallLockKey(Guid repositoryId, string? pluginTypeId)
        => $"plugin-install:{repositoryId:N}:{(string.IsNullOrWhiteSpace(pluginTypeId) ? UnresolvedIdentityKeyPart : pluginTypeId.Trim().ToLowerInvariant())}";

    internal static string UpdateStartLockKey(string pluginTypeId)
        => $"plugin-update-start:{pluginTypeId.Trim().ToLowerInvariant()}";

    private static string NormalizePluginTypeId(string pluginTypeId)
        => pluginTypeId.Trim().ToLowerInvariant();

    internal static Task<PluginInstance?> OldestInstanceAsync(
        ReeveDbContext db, string pluginTypeId, CancellationToken cancellationToken)
    {
        var key = NormalizePluginTypeId(pluginTypeId);
        return db.PluginInstances.AsNoTracking()
            .Where(i => i.PluginTypeId.Trim().ToLower() == key && i.DeletingSinceUtc == null)
            .OrderBy(i => i.CreatedAtUtc).ThenBy(i => i.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task EnsurePreparedWorkloadMembersUnchangedAsync(
        string pluginTypeId,
        IReadOnlyCollection<Guid> preparedMemberIds,
        CancellationToken cancellationToken)
    {
        var normalizedTypeId = NormalizePluginTypeId(pluginTypeId);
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
                InstallInProgressReason,
                "The plugin's workload instances changed while its update was being prepared. Nothing was started; retry the update.");
        }
    }

    internal static TimeSpan InstallLockWaitFor(bool isAutoUpdate, int configuredSeconds)
        => isAutoUpdate ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Max(0, configuredSeconds));

    private async Task<IClusterMutex> AcquireInstallLockAsync(
        Guid repositoryId, string version, bool isAutoUpdate, CancellationToken cancellationToken)
    {
        var identity = await ResolveInstallPluginTypeIdAsync(repositoryId, version, cancellationToken);
        for (var attempt = 0; ; attempt++)
        {
            var handle = await AcquireIdentityKeyAsync(repositoryId, identity, isAutoUpdate, cancellationToken);
            string? underLock;
            try
            {
                underLock = await ResolveInstallPluginTypeIdAsync(repositoryId, version, cancellationToken);
            }
            catch
            {
                await handle.DisposeAsync();
                throw;
            }

            if (InstallLockKey(repositoryId, identity) == InstallLockKey(repositoryId, underLock))
            {
                return handle;
            }

            await handle.DisposeAsync();
            if (attempt >= MaxInstallIdentityRekeys)
            {
                throw new PluginInstallFailedException(
                    InstallInProgressReason,
                    $"Release '{version}' is being re-synced and changed identity while acquiring its install lock. Nothing was changed — try again.");
            }

            identity = underLock;
        }
    }

    private Task<IClusterMutex> AcquireIdentityKeyAsync(
        Guid repositoryId, string? pluginTypeId, bool isAutoUpdate, CancellationToken cancellationToken)
        => AcquireKeyAsync(
            InstallLockKey(repositoryId, pluginTypeId), isAutoUpdate,
            $"Another install of '{pluginTypeId ?? "this release"}' is already running. Nothing was changed — try again once it finishes.",
            cancellationToken);

    internal async Task<IClusterMutex> HoldUpdateStartAsync(
        string pluginTypeId, Guid instanceId, bool isAutoUpdate, CancellationToken cancellationToken)
    {
        var held = await AcquireKeyAsync(
            UpdateStartLockKey(pluginTypeId), isAutoUpdate,
            $"An update of '{pluginTypeId}' is being started, or one of its instances is being deleted. The permission grant was saved; no update was started — try again once that finishes.",
            cancellationToken);
        try
        {
            if (await db.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId, cancellationToken))
            {
                return held;
            }
        }
        catch
        {
            await held.DisposeAsync();
            throw;
        }

        await held.DisposeAsync();
        throw new PluginInstallFailedException(
            InstanceDeletedReason,
            $"Plugin instance '{instanceId}' was deleted while its update was being prepared. The permission grant was saved; no update was started.");
    }

    private async Task<IClusterMutex> AcquireKeyAsync(
        string lockKey, bool isAutoUpdate, string refusal, CancellationToken cancellationToken)
    {
        var budget = InstallLockWaitFor(isAutoUpdate, options.InstallLockWaitSeconds);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            IClusterMutex? handle = null;
            try
            {
                handle = await lockProvider.TryAcquireAsync(lockKey, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Plugin install: acquiring {LockKey} faulted; retrying inside the budget.", lockKey);
            }

            if (handle is not null)
            {
                return handle;
            }

            if (elapsed.Elapsed >= budget)
            {
                logger.LogWarning("Plugin install: {LockKey} stayed held for {Budget}; refusing.", lockKey, budget);
                throw new PluginInstallFailedException(InstallInProgressReason, refusal);
            }

            await Task.Delay(InstallLockPollInterval, cancellationToken);
        }
    }

    private static bool IsGrantIdentityConflict(DbUpdateException exception)
        => exception.InnerException is Npgsql.PostgresException { SqlState: "23505" } violation
            && violation.ConstraintName?.Contains("plugin_grants", StringComparison.Ordinal) == true;

    private async Task<string?> ResolveInstallPluginTypeIdAsync(
        Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        var release = await db.PluginRepositoryReleases
            .FirstOrDefaultAsync(r => r.RepositoryId == repositoryId && r.Version == version, cancellationToken);
        if (release is null)
        {
            return null;
        }

        await db.Entry(release).ReloadAsync(cancellationToken);

        try
        {
            var pluginTypeId = ParseManifest(release.ManifestJson, logger).PluginTypeId;
            return string.IsNullOrWhiteSpace(pluginTypeId) ? null : pluginTypeId;
        }
        catch (PluginInstallFailedException)
        {
            return null;
        }
    }

    private async Task<InstallPluginFromRepositoryResponse> InstallInternalAsync(
        Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, bool isAutoUpdate,
        CancellationToken installLockLost, CancellationToken cancellationToken, CapabilityCaller caller = CapabilityCaller.Actor)
    {
        var repo = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken)
            ?? throw new PluginInstallFailedException("repository_not_found", $"Plugin repository '{repositoryId}' was not found.");

        var release = await db.PluginRepositoryReleases
            .FirstOrDefaultAsync(r => r.RepositoryId == repositoryId && r.Version == request.Version, cancellationToken)
            ?? throw new PluginInstallFailedException("release_not_found", $"Release '{request.Version}' not found for repository '{repo.Slug}'.");

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.install.started", "PluginRepositoryRelease", release.Id, new { repo.Slug, release.Version }),
            cancellationToken);

        ManifestDocument manifest;
        try
        {
            PluginManifestLimits.Refuse(release.ManifestJson);
            manifest = ParseManifest(release.ManifestJson, logger);
            RefuseDeclarationProblem(manifest);
        }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id, new { repo.Slug, release.Version, reason = ex.Reason }),
                cancellationToken);
            throw;
        }

        try { RefuseBuildsOutsideOci(manifest, repo.Provider); }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                    new { repo.Slug, release.Version, reason = ex.Reason, detail = ex.Message }),
                cancellationToken);
            throw;
        }

        await EnforceUniformHostBuildGateAsync(actorUserId, repo, release, manifest, cancellationToken);

        if (manifest.Deployment is not null)
        {
            await providerSwitchGate.EnsureNoneAsync(cancellationToken);
        }

        if (DeclaresComponentImage(manifest.Deployment))
        {
            var reason = "invalid_manifest";
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                    new { repo.Slug, release.Version, reason, detail = "image_component_reserved_for_bundled" }),
                cancellationToken);
            throw new PluginInstallFailedException(
                reason,
                ComponentImageRefusal);
        }

        if (repo.Provider == PluginRepositoryProvider.Oci)
        {
            if (!Reeve.Application.Repositories.OciReference.TryParse(release.AssetDownloadUrl, out var ociRef)
                || !hostPolicy.IsHostAllowed(ociRef.Host))
            {
                var reason = "untrusted_host";
                await auditWriter.WriteAsync(
                    new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id, new { repo.Slug, release.Version, reason }),
                    cancellationToken);
                throw new PluginInstallFailedException(reason, "OCI registry host is not on the allowlist.");
            }
        }
        else if (!ResolveProvider(repo.Provider).IsAllowedHost(release.AssetDownloadUrl))
        {
            var reason = "untrusted_host";
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id, new { repo.Slug, release.Version, reason }),
                cancellationToken);
            throw new PluginInstallFailedException(reason, "Asset download URL host is not on the provider allowlist.");
        }

        var isWasm = manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Wasm;
        var entryAssetName = isWasm ? manifest.ModuleAssetName : manifest.DllAssetName;
        var entryAssetRegex = isWasm ? ModuleAssetNameRegex : DllAssetNameRegex;
        if (string.IsNullOrEmpty(entryAssetName) || !entryAssetRegex.IsMatch(entryAssetName))
        {
            var reason = "invalid_asset_name";
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id, new { repo.Slug, release.Version, reason }),
                cancellationToken);
            throw new PluginInstallFailedException(reason, $"entry asset name '{entryAssetName}' does not match the required pattern for loader '{manifest.Loader}'.");
        }

        if (IsReservedPluginTypeId(manifest.PluginTypeId))
        {
            var reason = "reserved_plugin_type_id";
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                    new { repo.Slug, release.Version, reason, manifest.PluginTypeId }),
                cancellationToken);
            throw new PluginInstallFailedException(reason,
                $"pluginTypeId '{manifest.PluginTypeId}' is reserved: it is an api/plugins route segment or the platform's own plugin type id.");
        }

        if (Reeve.Application.Plugins.PluginTypeIdRule.IsUnroutable(manifest.PluginTypeId))
        {
            var reason = "unroutable_plugin_type_id";
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                    new { repo.Slug, release.Version, reason, manifest.PluginTypeId }),
                cancellationToken);
            throw new PluginInstallFailedException(reason,
                $"pluginTypeId '{manifest.PluginTypeId}' contains '/', and every per-type route under api/plugins "
                + "binds a single path segment — no URL could address the installed plugin. "
                + "Remove the separator and re-release the plugin.");
        }

        if (Reeve.Application.Plugins.PluginTypeIdRule.ClaimsReservedStorageNamespace(manifest.PluginTypeId))
        {
            var reason = "reserved_storage_namespace";
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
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
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                    new { repo.Slug, release.Version, reason, manifest.PluginTypeId }),
                cancellationToken);
            throw new PluginInstallFailedException(reason,
                $"pluginTypeId '{manifest.PluginTypeId}' is declared with leading or trailing whitespace. "
                + "It would be stored trimmed under a different identity — strip the whitespace and re-release the plugin.");
        }

        if (HostRefusal(release.ManifestJson, manifest.PluginTypeId, release.Version, hostRuntime, compatibilityEnforcer,
                unattended: isAutoUpdate) is { } hostRefusal)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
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
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                    new { repo.Slug, release.Version, reason = "instance_not_found", requestedInstanceId = request.InstanceId }),
                cancellationToken);
            throw new PluginInstallFailedException("instance_not_found", "The requested plugin instance does not belong to this plugin type.");
        }

        if (requestedTargetInstance is { IsDeleting: true })
            throw new PluginInstanceDeletingException(requestedTargetInstance.Id);

        var typeKey = NormalizePluginTypeId(manifest.PluginTypeId);
        var typeInstances = (await db.PluginInstances.AsNoTracking().ToListAsync(cancellationToken))
            .Where(p => NormalizePluginTypeId(p.PluginTypeId) == typeKey)
            .OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Id).ToList();
        if (request.InstanceId is null && typeInstances.Count > 0)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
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
                    new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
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

        var baseline = ResolveUpdateBaseline(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken), manifest.PluginTypeId);
        var cheaplyEligible = ShouldInterceptForWorkloadUpdate(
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
        var interceptForWorkloadUpdate = ShouldInterceptForWorkloadUpdate(
            baseline.PreviousVersion, isUpdate: baseline.IsUpdate, release.Version, hasDeployment,
            workloadInstanceCount);

        if (manifest.Deployment is { } reseedDeployment && request.DeploymentParameters is { } submittedParameters)
        {
            request = request with
            {
                DeploymentParameters = await ReseedOmittedReservedParametersAsync(
                    reseedDeployment, targetInstance, submittedParameters, targetWorkloadRows, cancellationToken),
            };
        }

        WorkloadSecretBindingPolicy.WorkloadChange[] workloadBindingChanges = [];
        IReadOnlyDictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters> workloadCandidates =
            new Dictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters>(StringComparer.Ordinal);
        if (manifest.Deployment is { } secretDeployment)
        {
            var secretParameters = interceptForWorkloadUpdate && !targetHasWorkloads
                ? EmptyDeploymentParameters
                : request.DeploymentParameters ?? EmptyDeploymentParameters;
            var decisionInstance = targetInstance;
            IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance> decisionRows = targetWorkloadRows;
            if (interceptForWorkloadUpdate && !targetHasWorkloads)
            {
                decisionInstance = instancesWithWorkloads.FirstOrDefault();
                decisionRows = decisionInstance is not null
                    && workloadRowsByInstance.TryGetValue(decisionInstance.Id, out var fallbackRows)
                        ? fallbackRows
                        : [];
            }
            var priorParameters = decisionRows.Count == 0
                ? new Dictionary<string, IReadOnlyDictionary<string, string?>>(StringComparer.Ordinal)
                : PriorParametersByWorkload(decisionRows.Select(row =>
                    (row.WorkloadId, (IReadOnlyDictionary<string, string?>)row.GetResolvedParameters())));
            var ambiguousKeys = AmbiguousExistingClaimKeys(secretDeployment);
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
        var effectiveParameters = EffectiveParametersByWorkload(workloadCandidates);
        var approvalProvider = await ResolveConsentProviderAsync(manifest.PluginTypeId, cancellationToken);
        try
        {
            (deploymentRequiresApproval, candidateConsent) = JudgeConsentCandidate(
                manifest.Deployment, effectiveParameters, request.DeploymentParameters,
                DescribeProvider(approvalProvider), isAutoUpdate);
        }
        catch (Reeve.Workloads.Domain.DesiredSpec.WorkloadParameterResolutionException ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                    new { repo.Slug, release.Version, reason = WorkloadParameterValueInvalidReason, parameter = ex.ParameterName }),
                cancellationToken);
            throw new PluginInstallFailedException(WorkloadParameterValueInvalidReason, ex.Message, ex);
        }
        catch (Exception ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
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

            var consentCoveredByPriorInstall = await IsConsentCoveredByPriorInstallAsync(
                repositoryId, manifest, candidateConsent, cancellationToken);

            if (caller == CapabilityCaller.Actor
                && !capabilities.IsOn(CapabilitySwitches.PrivilegedInstall)
                && !consentCoveredByPriorInstall && candidateConsent is not null
                && Reeve.Infrastructure.Workloads.Consent.PrivilegedWideningJudge.Widens(candidateConsent))
            {
                capabilities.Ensure(CapabilitySwitches.PrivilegedInstall, caller, "Consenting to a privileged workload install is refused.");
            }

            switch (EvaluateWorkloadApprovalGate(
                deploymentRequiresApproval: true,
                callerHoldsApprove: callerHoldsApprove,
                consentAcknowledged: request.WorkloadConsentAcknowledged,
                isAutoUpdate: false,
                consentCoveredByPriorInstall: consentCoveredByPriorInstall))
            {
                case WorkloadApprovalGateResult.MissingApprovePermission:
                    await auditWriter.WriteAsync(
                        new AuditEntry(actorUserId, "plugin.install.forbidden", "PluginRepositoryRelease", release.Id,
                            new { repo.Slug, release.Version, manifest.PluginTypeId, reason = "workloads_approve_required" }),
                        cancellationToken);
                    await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.WorkloadsApprove, cancellationToken);
                    break;

                case WorkloadApprovalGateResult.MissingAcknowledgement:
                    await auditWriter.WriteAsync(
                        new AuditEntry(actorUserId, "plugin.install.forbidden", "PluginRepositoryRelease", release.Id,
                            new { repo.Slug, release.Version, manifest.PluginTypeId, reason = "workload_consent_required" }),
                        cancellationToken);
                    throw new PluginInstallFailedException(
                        "workload_consent_required",
                        "This deployment requests host privileges; you must acknowledge the deployment consent panel before installing.");

                case WorkloadApprovalGateResult.Allowed:
                default:
                    if (!request.WorkloadConsentAcknowledged && consentCoveredByPriorInstall)
                    {
                        await auditWriter.WriteAsync(
                            new AuditEntry(actorUserId, "plugin.install.consent_covered", "PluginRepositoryRelease", release.Id,
                                new { repo.Slug, release.Version, manifest.PluginTypeId, reason = "covered_by_recorded_consent" }),
                            cancellationToken);
                    }
                    break;
            }
        }

        var (effectiveCodes, effectiveTypes, effectiveHosts) = DeriveEffectiveGrant(
            manifest.Permissions, request.GrantedPermissions, request.GrantedDeviceTypes, request.GrantedHosts);

        if (!isAutoUpdate)
        {
            var missingRequired = MissingRequiredCodes(manifest.Permissions, effectiveCodes);
            if (missingRequired.Count > 0)
            {
                await auditWriter.WriteAsync(
                    new AuditEntry(actorUserId, "plugin.install.forbidden", "PluginRepositoryRelease", release.Id,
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

        await EnforceNetworkAttachmentGateAsync(
            actorUserId, repo, release, manifest.PluginTypeId, manifest.Deployment, request, effectiveParameters, isAutoUpdate, cancellationToken);

        await EnforceDeploymentFeasibilityGateAsync(
            actorUserId, repo, release, manifest, isAutoUpdate, cancellationToken);

        var pluginsRoot = ResolvePluginsRoot();
        var targetDir = Path.Combine(pluginsRoot, repositoryId.ToString("D"), release.Version);
        var isList = manifest.Builds is not null;
        var targetPath = targetDir;
        if (!isList && !TryEntryPathIn(release.ManifestJson, targetDir, entryAssetName, out targetPath))
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                    new { repo.Slug, release.Version, reason = "invalid_manifest" }),
                cancellationToken);
            throw new PluginInstallFailedException("invalid_manifest", "The plugin manifest names no usable entry.");
        }

        var fullTarget = Path.GetFullPath(targetPath);
        var fullDir = Path.GetFullPath(targetDir);
        if (!isList && !fullTarget.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !fullTarget.StartsWith(fullDir + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id, new { repo.Slug, release.Version, reason = "invalid_asset_name" }),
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
                ociLayerBlob = await DownloadOciTarAndExtractAsync(release.AssetDownloadUrl, release.Sha256, token, layerStaging.Directory, stagedPath, BuildEntries(manifest), cancellationToken);
            }
            else
            {
                var provider = ResolveProvider(repo.Provider);
                var token = repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null;
                var assetToken = CredentialFor(repo, release.AssetDownloadUrl, token);
                await DownloadAndVerifyAsync(release.AssetDownloadUrl, stagedPath, release.Sha256, provider, assetToken, cancellationToken);
            }
        }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id, new { repo.Slug, release.Version, reason = ex.Reason }),
                cancellationToken);
            throw;
        }

        var signingCandidates = PluginSigningKeyResolver.ResolveForRepository(repo, await trustedKeysSource.ReadAsync(cancellationToken));
        VerifiedBuilds? verified;
        string inspectedPath = stagedPath;
        try
        {
            verified = VerifyStagedArtifact(manifest, release.ManifestJson, layerStaging.Directory, stagedPath, signingCandidates);
        }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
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
                    new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                        new
                        {
                            repo.Slug, release.Version, reason = entryRefusal.Reason, requiredRuntimeMajor = entryRefusal.RequiredRuntimeMajor,
                            requiredHostVersion = entryRefusal.RequiredHostVersion?.ToString(),
                        }),
                    cancellationToken);
                throw new PluginInstallFailedException(entryRefusal.Reason, DescribeEntryRefusal(entryRefusal, hostRuntime));
            }
        }

        var (sigResult, signatureBlocksInstall) = verified is not null
            ? (verified.Signature, options.RequireSignature && verified.Signature.Status != SignatureStatus.Verified)
            : ResolveInstallSignature(
                stagedPath,
                isWasm,
                Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(release.ManifestJson).Signature,
                manifest.SignedBy,
                signingCandidates,
                options.RequireSignature,
                options.RequireSignatureWasm);

        if (signatureBlocksInstall)
        {
            var reason = sigResult.Reason ?? "signature_required";
            var auditAction = sigResult.Status == SignatureStatus.Unsigned
                ? "plugin.signature.unsigned"
                : "plugin.signature.rejected";

            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, auditAction, "PluginRepositoryRelease", release.Id, new
                {
                    repo.Slug,
                    release.Version,
                    reason,
                }),
                cancellationToken);

            throw new PluginInstallFailedException("signature_required",
                $"Plugin signature verification failed ({reason}). {(isWasm ? "Plugins:RequireSignatureWasm" : "Plugins:RequireSignature")} is enabled.");
        }

        var sigAuditAction = sigResult.Status switch
        {
            SignatureStatus.Verified => "plugin.signature.verified",
            SignatureStatus.Unsigned => "plugin.signature.unsigned",
            _ => "plugin.signature.rejected",
        };

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, sigAuditAction, "PluginRepositoryRelease", release.Id, new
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
            sigResult.VerifyingPublicKeyEd25519,
            manifest.Capabilities,
            manifest.Version,
            AnomalyDigest(manifest, release.Sha256),
            manifest.Loader);

        var previousSnapshot = await BuildPreviousSnapshotAsync(repositoryId, manifest.PluginTypeId, release.Version, cancellationToken);
        var anomalies = PluginUpdateAnomalyDetector.Detect(previousSnapshot, candidateSnapshot)
            .Concat(await SourceChangeAnomaliesAsync(repositoryId, manifest.PluginTypeId, cancellationToken))
            .ToList();
        var acknowledged = new HashSet<string>(request.AcknowledgedAnomalies ?? Array.Empty<string>(), StringComparer.Ordinal);
        var unacknowledged = anomalies.Where(a => !acknowledged.Contains(a.Code)).ToList();

        if (unacknowledged.Count > 0)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.update.anomaly_detected", "PluginRepositoryRelease", release.Id, new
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
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                    new { repo.Slug, release.Version, reason = "invalid_manifest", faults = hostFaults.Select(f => f.Code.ToString()), detail }),
                cancellationToken);
            throw new PluginInstallFailedException("invalid_manifest", $"Manifest 'hosts': {detail}");
        }

        if (anomalies.Count > 0)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.confirmed", "PluginRepositoryRelease", release.Id, new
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
                    await auditWriter.WriteAsync(new AuditEntry(actorUserId, "secrets.unbind", "PluginInstance", targetInstance.Id, new { field = key, reference = previous }), cancellationToken);
                if (SecretReferenceParser.IsReference(current))
                    await auditWriter.WriteAsync(new AuditEntry(actorUserId, "secrets.bind", "PluginInstance", targetInstance.Id, new { field = key, reference = current }), cancellationToken);
            }
        }
        else
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        PluginOperationAbandonedException.ThrowIfLost("committing its record", installLockLost);

        try
        {
            await PutInstalledArtifactAsync(release, stagedPath, ociLayerBlob, cancellationToken);
        }
        catch (PluginInstallFailedException ex)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id, new { repo.Slug, release.Version, reason = ex.Reason }),
                cancellationToken);
            throw;
        }

        layerStaging.Promote(targetDir);
        TrySetRestrictivePosixPermissions(targetDir);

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
                cancellationToken, sigResult.Status, sigResult.VerifyingPublicKeyEd25519,
                release.Sha256, release.ManifestJson, auditWriter);
            await PluginInstallationWriter.RetireOtherSourcesAsync(db, repositoryId, manifest.PluginTypeId, cancellationToken);
        }
        else
        {
            await PluginInstallationWriter.StageVerdictAsync(
                db, repositoryId, manifest.PluginTypeId, release.Version,
                sigResult.Status, sigResult.VerifyingPublicKeyEd25519, cancellationToken);
        }

        if (ShouldRecordConsentedProfile(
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
                InstallInProgressReason,
                $"Another install of '{manifest.PluginTypeId}' committed its grant first. Nothing was granted here — try again.",
                ex);
        }

        cancellationToken = CancellationToken.None;

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.permissions.granted", "PluginRepositoryRelease", release.Id, new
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
                    ? CanonicalDeploymentParameters(request.DeploymentParameters)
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
                        var memberJudged = await JudgeWorkloadUpdateAsync(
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
                    staging = await InitiateWorkloadUpdateCohortAsync(
                        actorUserId, repo, release, repositoryId, manifest.PluginTypeId, release.Version, updatedInstance.Id,
                        memberJudgements, operatorParameters, adoptedResourceWorkloadIds, grantForConsent, judged.Required,
                        candidateConsent?.AttachmentNames ?? NoAttachmentNames, isAutoUpdate, cancellationToken);
                }
                else
                {
                    judged = await JudgeWorkloadUpdateAsync(
                        actorUserId, repo, release, manifest, updatedInstance, grantForConsent, operatorParameters,
                        adoptedResourceWorkloadIds, isAutoUpdate, cancellationToken);
                    if (judged is null)
                    {
                        return new InstallPluginFromRepositoryResponse(
                            manifest.PluginTypeId, release.Version, targetPath,
                            RequiresRestart: false, WorkloadUpdateIntentId: null);
                    }

                    staging = await InitiateWorkloadUpdateAsync(
                        actorUserId, repositoryId, manifest.PluginTypeId, release.Version, updatedInstance.Id, judged,
                        operatorParameters, adoptedResourceWorkloadIds, isAutoUpdate,
                        instancesWithWorkloads.Select(instance => instance.Id).ToArray(), cancellationToken);
                }

                if (staging.Answer == UpdateStagingAnswer.AlreadyInstalled)
                {
                    await auditWriter.WriteAsync(
                        new AuditEntry(actorUserId, "plugin.install.already_installed", "PluginInstance", updatedInstance.Id, new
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

                if (RefusalFor(staging, manifest.PluginTypeId, release.Version) is { } refusal)
                {
                    await auditWriter.WriteAsync(
                        new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                            new { repo.Slug, release.Version, manifest.PluginTypeId, reason = refusal.Reason, answer = staging.Answer.ToString() }),
                        cancellationToken);
                    throw refusal;
                }

                var initiation = staging.Initiation!;

                if (initiation.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.AlreadyInProgress
                    && initiation.SubmittedParametersDiffer)
                {
                    await auditWriter.WriteAsync(
                        new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                            new { repo.Slug, release.Version, manifest.PluginTypeId, reason = UpdateAlreadyInProgressReason }),
                        cancellationToken);

                    throw new PluginInstallFailedException(
                        UpdateAlreadyInProgressReason,
                        "An update of this plugin is already running with different deployment parameters. Wait for it to "
                        + "finish, or abandon it before its roll starts, before submitting new parameter values. If its roll is "
                        + "halted, the roll has to be retried or given up first, and the update has to end after that.");
                }

                if (initiation.Outcome is Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.Refused
                    or Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.PreconditionFailed)
                {
                    var failedReason = initiation.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.Refused
                        ? WorkloadUpdateRefusedReason
                        : DeploymentInfeasibleReason;
                    await auditWriter.WriteAsync(
                        new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                            new { repo.Slug, release.Version, manifest.PluginTypeId, reason = failedReason }),
                        cancellationToken);

                    throw new PluginInstallFailedException(
                        failedReason,
                        initiation.RefusalMessage ?? "The candidate release cannot be applied to the installed deployment.");
                }

                if (cohortMembers.Length == 1
                    && initiation.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.Started)
                {
                    await RecordUpdateConsentAsync(grantForConsent, judged.Required, candidateConsent?.AttachmentNames ?? NoAttachmentNames, onlyMissing: isAutoUpdate, cancellationToken);
                }

                if (initiation.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.Started
                    && workloadBindingChanges.Length > 0)
                    await AuditWorkloadBindingChangesAsync(actorUserId, updatedInstance.Id, workloadBindingChanges, cancellationToken);

                await auditWriter.WriteAsync(
                    new AuditEntry(actorUserId, "plugin.update.workload_intent_started", "PluginInstance", updatedInstance.Id, new
                    {
                        repo.Slug,
                        release.Version,
                        manifest.PluginTypeId,
                        isAutoUpdate,
                        outcome = initiation.Outcome.ToString(),
                        intentId = initiation.IntentId,
                    }),
                    cancellationToken);

                LogDeploymentBearingUpdateRoutedThrough(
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
                ? FilterAmbiguousRestoreBindings(manifest.Deployment, request.DeploymentParameters!)
                : null;
            var materialized = false;
            try
            {
                var materializeOutcome = consentEnforcer is null
                    ? (Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome?)null
                    : (await consentEnforcer.MaterializeAsync(
                        targetInstance.Id,
                        materializeParameters ?? EmptyDeploymentParameters,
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
                var appliedWorkloads = await ApplyDeploymentParametersAsync(
                    workloadInstanceRepository, workloadLifecycle, targetInstance.Id, manifest.Deployment,
                    request.DeploymentParameters!, workloadCandidates, logger, CancellationToken.None);
                var auditedChanges = workloadBindingChanges.Where(change => appliedWorkloads.Contains(change.WorkloadId)).ToArray();
                await AuditWorkloadBindingChangesAsync(actorUserId, targetInstance.Id, auditedChanges, CancellationToken.None);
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

        var hotLoad = new NativeHotLoadResult(Runtime.ActivationRemedy.None);
        WasmRegisterOutcome? outcome = null;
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

            hotLoad = JudgeWasmInstall(
                pluginInstanceManager, targetInstance?.Id, release.Version, activation, hostFailure,
                stopping: runtimeRecords.IsStopping, logger);
            outcome = activation?.Registration;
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
                    if (Reeve.Application.Versioning.PluginEntry.Refused.IsCuredByHostUpgrade(nativeRegistration?.DeclineReason))
                        await auditWriter.WriteAsync(new AuditEntry(actorUserId, "plugin.load.rejected", "PluginType",
                            null, new { pluginTypeId = manifest.PluginTypeId, reason = nativeRegistration!.DeclineReason }),
                            cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                LogPluginInstallHotRegisteringNative(logger, manifest.PluginTypeId);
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

            hotLoad = await HotLoadNativeInstancesAsync(
                pluginInstanceManager, typeInstances.Select(p => p.Id), typeInstances.Where(p => p.IsEnabled).Select(p => p.Id),
                manifest.PluginTypeId, release.Version, registration, logger, cancellationToken,
                inSafeMode: safeModeState.IsActive, stopping: runtimeRecords.IsStopping,
                afterLoads: preparedParts is null
                    ? null
                    : loads => NativeActivationTail.AfterAsync(preparedParts, loads, cancellationToken));
        }

        await TryIncrementInstallCountAsync(repo.Id, release.Version, cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.install.succeeded", "PluginRepositoryRelease", release.Id, new
            {
                repo.Slug,
                release.Version,
                manifest.PluginTypeId,
                assemblyPath = targetPath,
            }),
            cancellationToken);

        var (requiresRestart, hostUpgradeReason, artifactRejectedReason) = ResponseFields(hotLoad);
        return new InstallPluginFromRepositoryResponse(
            manifest.PluginTypeId, release.Version, targetPath,
            RequiresRestart: requiresRestart,
            HostUpgradeReason: hostUpgradeReason,
            ArtifactRejectedReason: artifactRejectedReason);
    }

    internal static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> PriorParametersByWorkload(
        IEnumerable<(string WorkloadId, IReadOnlyDictionary<string, string?> Parameters)> rows) =>
        rows.GroupBy(row => row.WorkloadId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => (IReadOnlyDictionary<string, string?>)group.SelectMany(row => row.Parameters)
                    .GroupBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToDictionary(parameter => parameter.Key,
                        parameter => parameter.Select(pair => pair.Value).Distinct(StringComparer.Ordinal).Take(2).ToArray() is { Length: 1 } values
                            ? values[0]
                            : null,
                        StringComparer.Ordinal),
                StringComparer.Ordinal);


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

    internal static PluginInstallFailedException? RefusalFor(UpdateStaging staging, string pluginTypeId, string version)
        => staging.Answer switch
        {
            UpdateStagingAnswer.RunningUpdateTargetsOtherVersion => new PluginInstallFailedException(
                InstallInProgressReason,
                $"An update of '{pluginTypeId}' to {staging.RunningTarget} is running, so {version} was not staged. Try again once it finishes; if its roll is halted, the roll has to be retried or given up first, and the update has to end after that."),
            UpdateStagingAnswer.InstalledButParametersNotApplied => new PluginInstallFailedException(
                InstallInProgressReason,
                $"'{pluginTypeId}' just finished updating to {version}, so the submitted deployment parameters were not applied. Submit them again."),
            _ => null,
        };

    internal static bool ParametersAreStored(
        IReadOnlyDictionary<string, string?> submitted,
        IEnumerable<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance> rows,
        Reeve.Workloads.Core.WorkloadParameterSecretCodec codec)
        => WorkloadSecretBindingPolicy.MatchesStored(submitted,
            rows.Select(row => (IReadOnlyDictionary<string, string?>)row.GetResolvedParameters()), codec);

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
        await using var updateStart = await HoldUpdateStartAsync(pluginTypeId, pluginInstanceId, isAutoUpdate, cancellationToken);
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
        await using var updateStart = await HoldUpdateStartAsync(pluginTypeId, clickedInstanceId, isAutoUpdate, cancellationToken);
        await EnsurePreparedWorkloadMembersUnchangedAsync(
            pluginTypeId, members.Select(member => member.Instance.Id).ToArray(), cancellationToken);

        if (await hostBuilds.FindSplitAsync(cancellationToken) is { } split)
        {
            var reason = split.IsMissingSelf
                ? PluginInstallFailedException.HostMembershipUnconfirmedReason
                : PluginInstallFailedException.HostBuildsMixedReason;
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
                    new { repo.Slug, release.Version, manifestPluginTypeId = pluginTypeId, reason }),
                cancellationToken);
            throw new PluginInstallFailedException(
                reason,
                $"{split.Description} A workload update cohort is not started until every replica runs this host build; retry then.");
        }

        var installation = Reeve.Domain.Entities.PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken), pluginTypeId);
        var landedFromThisRepository = installation is not null
            && installation.RepositoryId == repositoryId
            && string.Equals(installation.InstalledVersion, version, StringComparison.Ordinal);
        var active = false;
        if (landedFromThisRepository)
        {
            foreach (var member in members)
            {
                if (await activeUpdates.ForInstanceAsync(member.Instance.Id, cancellationToken) is not null)
                {
                    active = true;
                    break;
                }
            }
        }

        if (landedFromThisRepository && !active)
        {
            var nothingToApply = adoptedResourceWorkloadIds is not { Count: > 0 }
                && (operatorParameters is not { Count: > 0 }
                    || ParametersAreStored(
                        operatorParameters,
                        await workloadInstanceRepository.ListByPluginInstanceAsync(clickedInstanceId, cancellationToken), workloadParameterSecretCodec));
            return new UpdateStaging(nothingToApply
                ? UpdateStagingAnswer.AlreadyInstalled
                : UpdateStagingAnswer.InstalledButParametersNotApplied);
        }

        PluginOperationAbandonedException.ThrowIfLost("starting the update cohort", updateStart.Lost);

        var cohortInitiator = workloadUpdateInitiator as Reeve.Workloads.Abstractions.Update.IWorkloadUpdateCohortInitiator;
        if (cohortInitiator is null)
        {
            throw new PluginInstallFailedException(
                InstallInProgressReason,
                "This host cannot start an update cohort yet. Retry after every host replica has been upgraded.");
        }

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
        var initiation = new Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationResult
        {
            Outcome = result.Outcome,
            IntentId = clickedIntentId,
            RefusalMessage = result.RefusalMessage,
            SubmittedParametersDiffer = result.SubmittedParametersDiffer,
            PointOfNoReturn = result.PointOfNoReturn,
        };
        if (result.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.Started
            && clickedIntentId is null)
        {
            initiation = Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationResult.Refused(
                "The update cohort did not return an intent for the requested instance.");
        }
        else if (result.Outcome == Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome.AlreadyInProgress
            && clickedIntentId is null)
        {
            throw new PluginInstallFailedException(
                UpdateAlreadyInProgressReason,
                "An update of this plugin is already running, but it does not include the requested instance. Wait for it to "
                + "finish before retrying; if its roll is halted, the roll has to be retried or given up first, and the update has to end after that.");
        }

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

    public async Task<PluginRepositoryDto> SetSigningKeyAsync(Guid actorUserId, Guid repositoryId, SetPluginRepositorySigningKeyRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        capabilities.Ensure(CapabilitySwitches.CustomRepositories, caller, "Setting or clearing a repository signing key is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        ArgumentNullException.ThrowIfNull(request);

        var repo = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken)
            ?? throw new PluginInstallFailedException("repository_not_found", $"Plugin repository '{repositoryId}' was not found.");

        if (!string.IsNullOrWhiteSpace(request.PublicKeyEd25519))
        {
            var validationErrors = PluginManifestSignatureValidator.ValidatePublicKey(request.PublicKeyEd25519);
            if (validationErrors.Count > 0)
                throw new ArgumentException($"Invalid public key: {string.Join("; ", validationErrors)}", nameof(request));
        }

        repo.SetSigningKey(request.PublicKeyEd25519, request.SignedByIdentifier);
        await db.SaveChangesAsync(cancellationToken);

        var revalidated = await RevalidateInstalledSignaturesAsync(repo, cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.repository.signing_key_updated", "PluginRepository", repo.Id, new
            {
                repo.Slug,
                hasKey = !string.IsNullOrWhiteSpace(repo.PublicKeyEd25519),
                signedByIdentifier = repo.SignedByIdentifier,
                revalidatedInstances = revalidated,
            }),
            cancellationToken);

        return MapRepoToDto(repo, await trustedKeysSource.ReadAsync(cancellationToken));
    }

    public async Task<IReadOnlyCollection<TrustedSigningKeyDto>> ListTrustedSigningKeysAsync(
        Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        if (trustedKeysConfig.IsManaged)
            return ManagedTrustedKeys.ToListing(await trustedKeysSource.ReadAsync(cancellationToken));

        var keys = await db.TrustedSigningKeys.AsNoTracking()
            .OrderBy(k => k.TrustedAtUtc).ThenBy(k => k.Id)
            .ToListAsync(cancellationToken);

        return keys.Select(MapTrustedKeyToDto).ToList();
    }

    public async Task<TrustedSigningKeyDto> TrustSigningKeyAsync(
        Guid actorUserId, TrustSigningKeyRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        trustedKeysConfig.EnsureWritable();

        ArgumentNullException.ThrowIfNull(request);

        var validationErrors = PluginManifestSignatureValidator.ValidatePublicKey(request.PublicKeyEd25519);
        if (validationErrors.Count > 0)
            throw new ArgumentException($"Invalid public key: {string.Join("; ", validationErrors)}", nameof(request));

        var key = request.PublicKeyEd25519.Trim();

        var existing = await db.TrustedSigningKeys
            .FirstOrDefaultAsync(k => k.PublicKeyEd25519 == key, cancellationToken);

        TrustedSigningKey entity;
        var reinstated = false;
        if (existing is null)
        {
            entity = new TrustedSigningKey(
                Guid.NewGuid(), key, request.SignedByIdentifier, actorUserId, clock.UtcNow, request.Note);
            db.TrustedSigningKeys.Add(entity);
        }
        else
        {
            entity = existing;
            if (!entity.IsActive)
            {
                entity.Reinstate(actorUserId, clock.UtcNow);
                reinstated = true;
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.signing_key.trusted", "TrustedSigningKey", entity.Id, new
            {
                fingerprint = PluginSigningKeyFingerprint.Compute(entity.PublicKeyEd25519),
                signedByIdentifier = entity.SignedByIdentifier,
                reinstated,
            }),
            cancellationToken);

        RequestSignatureRevalidation();

        return MapTrustedKeyToDto(entity);
    }

    public async Task<TrustedSigningKeyDto> RevokeTrustedSigningKeyAsync(
        Guid actorUserId, Guid trustedKeyId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        trustedKeysConfig.EnsureWritable();

        var entity = await db.TrustedSigningKeys.FirstOrDefaultAsync(k => k.Id == trustedKeyId, cancellationToken)
            ?? throw new PluginInstallFailedException("trusted_key_not_found", $"Trusted signing key '{trustedKeyId}' was not found.");

        entity.Revoke(actorUserId, clock.UtcNow);
        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "plugin.signing_key.revoked", "TrustedSigningKey", entity.Id, new
            {
                fingerprint = PluginSigningKeyFingerprint.Compute(entity.PublicKeyEd25519),
                signedByIdentifier = entity.SignedByIdentifier,
            }),
            cancellationToken);

        RequestSignatureRevalidation();

        return MapTrustedKeyToDto(entity);
    }

    private static TrustedSigningKeyDto MapTrustedKeyToDto(TrustedSigningKey key) => new(
        key.Id,
        key.PublicKeyEd25519,
        PluginSigningKeyFingerprint.Compute(key.PublicKeyEd25519),
        key.SignedByIdentifier,
        IsBuiltIn(key) ? null : key.TrustedByUserId,
        key.TrustedAtUtc,
        key.Note,
        key.IsActive,
        key.RevokedAtUtc,
        key.RevokedByUserId,
        IsBuiltIn(key) ? "builtin" : "db");

    private static bool IsBuiltIn(TrustedSigningKey key) =>
        key.TrustedByUserId == Reeve.Infrastructure.Persistence.SeedData.SeedIds.HostBuildTrusterId;

    private void RequestSignatureRevalidation()
    {
        try
        {
            trustedKeysRevalidation.Request();
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "Waking the trusted-keys revalidation job failed; its periodic check revalidates the stored signatures.");
        }
    }

    Task<int> IInstalledSignatureRevalidator.RevalidateAsync(TrustedKeysConfig trusted, CancellationToken cancellationToken) =>
        RevalidateAllInstalledSignaturesAsync(trusted, cancellationToken);

    private async Task<int> RevalidateAllInstalledSignaturesAsync(TrustedKeysConfig trustedKeys, CancellationToken cancellationToken)
    {
        var repos = await db.PluginRepositories.AsNoTracking().ToListAsync(cancellationToken);

        var total = 0;
        foreach (var repo in repos)
            total += await RevalidateInstalledSignaturesAsync(repo, cancellationToken, trustedKeys);

        return total;
    }

    private bool TryEntryPathIn(string manifestJson, string targetDir, string nonNativeAssetName, out string path)
    {
        var entry = Reeve.Application.Versioning.PluginEntryResolver.ResolveManifest(manifestJson, hostRuntime, targetDir).Entry;
        path = entry switch
        {
            Reeve.Application.Versioning.PluginEntry.Resolved native => native.EntryPath,
            Reeve.Application.Versioning.PluginEntry.NotNative => Path.Combine(targetDir, nonNativeAssetName),
            _ => string.Empty,
        };
        return path.Length > 0;
    }

    private string EntryPathIn(string manifestJson, string targetDir, string nonNativeAssetName) =>
        TryEntryPathIn(manifestJson, targetDir, nonNativeAssetName, out var path)
            ? path
            : throw new PluginInstallFailedException("invalid_manifest", "The plugin manifest names no usable entry.");

    internal async Task<int> RevalidateInstalledSignaturesAsync(
        PluginRepository repo,
        CancellationToken cancellationToken,
        TrustedKeysConfig? trustedKeys = null)
    {
        var repoRoot = Path.Combine(ResolvePluginsRoot(), repo.Id.ToString("D"));
        string[] versionDirs;
        try
        {
            if (!Directory.Exists(repoRoot)) return 0;
            versionDirs = Directory.GetDirectories(repoRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSigningKeyRevalidationPluginsRoot(logger, ex, repo.Id);
            return 0;
        }
        if (versionDirs.Length == 0) return 0;

        var candidates = PluginSigningKeyResolver.Resolve(
            repo.PublicKeyEd25519,
            repo.SignedByIdentifier,
            trustedKeys ?? await trustedKeysSource.ReadAsync(cancellationToken));

        var manifestByVersion = (await db.PluginRepositoryReleases.AsNoTracking()
                .Where(r => r.RepositoryId == repo.Id)
                .Select(r => new { r.Version, r.ManifestJson })
                .ToListAsync(cancellationToken))
            .GroupBy(r => r.Version, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().ManifestJson, StringComparer.Ordinal);

        var onDiskByType = new Dictionary<string, List<(string Version, string Dir, ManifestDocument Manifest, string Json)>>(StringComparer.Ordinal);
        foreach (var dir in versionDirs)
        {
            var version = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!manifestByVersion.TryGetValue(version, out var manifestJson)) continue;

            ManifestDocument manifest;
            try { manifest = ParseManifest(manifestJson); }
            catch (PluginInstallFailedException) { continue; }

            if (string.IsNullOrWhiteSpace(manifest.PluginTypeId)) continue;
            if (!onDiskByType.TryGetValue(manifest.PluginTypeId, out var forType))
                onDiskByType[manifest.PluginTypeId] = forType = [];
            forType.Add((version, dir, manifest, manifestJson));
        }
        if (onDiskByType.Count == 0) return 0;

        var installations = await db.PluginInstallations
            .Where(i => i.RepositoryId == repo.Id)
            .ToListAsync(cancellationToken);

        var updated = 0;
        foreach (var (typeId, forType) in onDiskByType)
        {
            var installation = PluginInstallationPrecedence.Pick(installations, typeId);
            if (installation is null) continue;

            var pinned = PickPinnedVersion(forType, installation.InstalledVersion);
            if (pinned is null)
            {
                logger.LogWarning(
                    "Signing-key revalidation: '{PluginTypeId}' is pinned at version {Installed}, which this replica "
                    + "does not hold (on disk: [{OnDisk}]). Its signature verdict is left untouched, because the "
                    + "loader refuses that record too.",
                    typeId, installation.InstalledVersion, string.Join(", ", forType.Select(c => c.Version)));
                continue;
            }
            var (_, dir, manifest, manifestJson) = pinned.Value;

            if (manifest.Loader != Reeve.PluginAbstractions.PluginLoaderKind.Native) continue;
            if (string.IsNullOrWhiteSpace(manifest.DllAssetName)) continue;
            SignatureVerificationResult result;
            if (manifest.Builds is not null)
            {
                try
                {
                    result = PluginBuildVerifier.Revalidate(manifestJson, dir, manifest.DllAssetName, manifest.SignedBy, candidates);
                }
                catch (PluginInstallFailedException ex)
                {
                    logger.LogWarning(
                        "Signing-key revalidation: the builds of '{PluginTypeId}' cannot be judged ({Detail}); its signature verdict is left untouched.",
                        typeId, ex.Message);
                    continue;
                }
            }
            else
            {
                var resolved = Reeve.Application.Versioning.PluginEntryResolver.Resolve(manifestJson, dir, hostRuntime);
                if (resolved.Entry is not Reeve.Application.Versioning.PluginEntry.Resolved selected) continue;
                var dllPath = selected.EntryPath;
                if (!File.Exists(dllPath)) continue;

                result = PluginSignatureVerifier.VerifyBuild(
                    dllPath, resolved.Release.Signature, manifest.SignedBy, candidates);
            }

            if (result.Status == installation.SignatureStatus
                && string.Equals(installation.VerifyingPublicKeyEd25519, result.VerifyingPublicKeyEd25519, StringComparison.Ordinal))
                continue;

            installation.SetSignature(result.Status, result.VerifyingPublicKeyEd25519);
            updated++;
        }

        if (updated > 0) await db.SaveChangesAsync(cancellationToken);
        return updated;

        static (string Version, string Dir, ManifestDocument Manifest, string Json)? PickPinnedVersion(
            List<(string Version, string Dir, ManifestDocument Manifest, string Json)> forType,
            string? installedVersion)
        {
            if (string.IsNullOrWhiteSpace(installedVersion))
            {
                var highest = forType[0];
                foreach (var candidate in forType)
                    if (IsHigherVersion(candidate.Version, highest.Version)) highest = candidate;
                return highest;
            }

            foreach (var candidate in forType)
                if (string.Equals(candidate.Version, installedVersion, StringComparison.Ordinal)) return candidate;
            foreach (var candidate in forType)
                if (string.Equals(candidate.Manifest.Version, installedVersion, StringComparison.OrdinalIgnoreCase)) return candidate;
            return null;
        }
    }

    private async Task MarkIndexYankedReleasesAsync(PluginRepository repo, CancellationToken cancellationToken)
    {
        var yanks = await Reeve.Infrastructure.Repositories.PluginIndexYanks.ForRepositoryAsync(db, repo, cancellationToken);
        await db.PluginRepositoryReleases.Where(r => r.RepositoryId == repo.Id).LoadAsync(cancellationToken);
        foreach (var release in db.PluginRepositoryReleases.Local.Where(r => r.RepositoryId == repo.Id))
        {
            var previous = release.YankedByIndexId is Guid markedBy
                ? new Reeve.Infrastructure.Repositories.IndexYankMark(markedBy, release.YankedForAllVersions)
                : (Reeve.Infrastructure.Repositories.IndexYankMark?)null;
            var mark = yanks.MarkFor(release.Version, previous);
            release.SetIndexYank(mark?.IndexId, mark?.AllVersions ?? false);
        }
    }

    private static bool IsHigherVersion(string candidate, string currentBest) =>
        AutoUpdateMatcher.TryParse(candidate, out var a) && AutoUpdateMatcher.TryParse(currentBest, out var b)
            ? AutoUpdateMatcher.Compare(a, b) > 0
            : string.CompareOrdinal(candidate, currentBest) > 0;

    public async Task SyncInternalAsync(
        Guid repositoryId, Guid? actorUserId, CancellationToken cancellationToken, CancellationToken syncLockLost = default)
    {
        var repo = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);
        if (repo == null)
        {
            logger.LogWarning("Plugin sync: repo {RepoId} disappeared mid-flight.", repositoryId);
            return;
        }

        var beforeCount = await db.PluginRepositoryReleases.CountAsync(r => r.RepositoryId == repo.Id, cancellationToken);
        var startedAt = clock.UtcNow;
        var addedReleases = new List<string>();
        var walkedDigests = new List<(string Tag, string Digest)>();
        var carried = UnsavedWork.Mark(db);

        try
        {
            var seenVersions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var indexRefusals = new List<string>();

            if (repo.Provider == PluginRepositoryProvider.Oci)
            {
                await SyncOciReleasesAsync(repo, seenVersions, addedReleases, indexRefusals, walkedDigests, syncLockLost, cancellationToken);
            }
            else
            {
                var provider = ResolveProvider(repo.Provider);
                var token = repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null;
                var releases = await provider.ListReleasesAsync(repo.Slug, token, cancellationToken);

                foreach (var release in releases)
                {
                    if (syncLockLost.IsCancellationRequested) break;

                    var version = release.Version;
                    if (string.IsNullOrWhiteSpace(version)) continue;

                    string manifestJson;
                    ManifestDocument manifest;
                    try
                    {
                        var manifestToken = CredentialFor(repo, release.ManifestAssetUrl, token);
                        manifestJson = await provider.DownloadManifestAsync(release.ManifestAssetUrl, manifestToken, cancellationToken);
                        PluginManifestLimits.Refuse(manifestJson);
                        manifest = ParseManifest(manifestJson, logger);
                        RefuseDeclarationProblem(manifest);
                        RefuseBuildsOutsideOci(manifest, repo.Provider);
                    }
                    catch (PluginInstallFailedException ex)
                    {
                        logger.LogWarning("Plugin sync: repo {Slug} release {Version} manifest invalid ({Reason}): {Detail} Skipping.", repo.Slug, version, ex.Reason, ex.Message);
                        continue;
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Plugin sync: repo {Slug} release {Version} manifest fetch failed; skipping.", repo.Slug, version);
                        continue;
                    }

                    var entryAssetName = manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Wasm
                        ? manifest.ModuleAssetName
                        : manifest.DllAssetName;
                    if (string.IsNullOrEmpty(entryAssetName))
                    {
                        logger.LogWarning(
                            "Plugin sync: repo {Slug} release {Version} loader '{Loader}' has no entry asset name; skipping.",
                            repo.Slug, version, manifest.Loader);
                        continue;
                    }

                    var assetUrl = provider.ResolveAssetUrl(repo.Slug, version, entryAssetName);
                    if (string.IsNullOrEmpty(assetUrl))
                    {
                        logger.LogWarning("Plugin sync: repo {Slug} release {Version} missing asset '{Name}'; skipping.", repo.Slug, version, entryAssetName);
                        continue;
                    }

                    var existing = await db.PluginRepositoryReleases
                        .FirstOrDefaultAsync(r => r.RepositoryId == repo.Id && r.Version == version, cancellationToken);

                    if (existing == null)
                    {
                        var entity = new PluginRepositoryRelease(
                            Guid.NewGuid(), repo.Id, version, release.ReleasedAtUtc, manifestJson,
                            assetUrl, manifest.Sha256, isYanked: false, clock.UtcNow);
                        db.PluginRepositoryReleases.Add(entity);
                        addedReleases.Add($"{repo.Slug}@{version}");
                    }
                    else if (!await KeepsInstalledReleaseAsync(repo, existing, manifestJson, manifest.Sha256, cancellationToken))
                    {
                        existing.Update(manifestJson, assetUrl, manifest.Sha256, release.ReleasedAtUtc, isYanked: false);
                    }

                    seenVersions.Add(version);
                    if (seenVersions.Count >= options.MaxReleasesPerRepo) break;
                }
            }

            if (syncLockLost.IsCancellationRequested)
            {
                carried.DiscardSince(db);
                LogPluginSyncRepoStoppedBefore(logger, repo.Slug);
                return;
            }

            await MarkIndexYankedReleasesAsync(repo, cancellationToken);
            if (indexRefusals.Count > 0)
                repo.MarkSyncError(string.Join(" ", indexRefusals), clock.UtcNow);
            else
                repo.MarkSyncSuccess(clock.UtcNow);
            await db.SaveChangesAsync(cancellationToken);
            foreach (var (walkedTag, walkedDigest) in walkedDigests)
                rejectedOciTags.RememberWalked(repo.Slug, walkedTag, walkedDigest);

            var afterCount = await db.PluginRepositoryReleases.CountAsync(r => r.RepositoryId == repo.Id, cancellationToken);

            LogPluginSyncRepoSyncedMs(logger, repo.Slug, (clock.UtcNow - startedAt).TotalMilliseconds, beforeCount, afterCount);

            if (addedReleases.Count > 0)
            {
                await auditWriter.WriteAsync(
                    new AuditEntry(actorUserId, "plugin.repository.synced", "PluginRepository", repo.Id, new
                    {
                        repo.Slug,
                        added = addedReleases,
                    }),
                    cancellationToken);
            }
        }
        catch (Exception ex)
        {
            var cancelled = cancellationToken.IsCancellationRequested;
            if (syncLockLost.IsCancellationRequested)
            {
                carried.DiscardSince(db, repo);
                logger.LogWarning(ex, "Plugin sync: repo {Slug} failed after its lock was lost; nothing recorded.", repo.Slug);
                throw;
            }

            var reason = ex is PluginInstallFailedException pife ? pife.Reason
                : cancelled ? "sync_cancelled"
                : "sync_error";
            var message = cancelled
                ? "Sync did not finish: it was cancelled before the release walk completed. Any releases listed below may be incomplete."
                : ex.Message;

            if (cancelled)
                logger.LogWarning(ex, "Plugin sync: repo {Slug} was cancelled mid-walk.", repo.Slug);
            else
                logger.LogError(ex, "Plugin sync: repo {Slug} sync failed ({Reason}).", repo.Slug, reason);

            try
            {
                await MarkIndexYankedReleasesAsync(repo, CancellationToken.None);
            }
            catch (Exception yankEx)
            {
                logger.LogWarning(yankEx, "Plugin sync: repo {Slug} failed, and its index yanks could not be applied to the recorded releases.", repo.Slug);
            }

            try
            {
                repo.MarkSyncError(message, clock.UtcNow);
                await db.SaveChangesAsync(CancellationToken.None);

                await auditWriter.WriteAsync(
                    new AuditEntry(actorUserId, "plugin.repository.sync_failed", "PluginRepository", repo.Id, new
                    {
                        repo.Slug,
                        reason,
                    }),
                    CancellationToken.None);
            }
            catch (Exception recordEx)
            {
                logger.LogError(recordEx, "Plugin sync: repo {Slug} failed AND the failure could not be recorded.", repo.Slug);
            }

            throw;
        }
    }

    internal async Task<bool> KeepsInstalledReleaseAsync(
        PluginRepository repo, PluginRepositoryRelease existing, string manifestJson, string sha256, CancellationToken cancellationToken)
    {
        var digest = sha256.Trim();
        if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) digest = digest["sha256:".Length..];
        if (string.Equals(existing.Sha256, digest, StringComparison.OrdinalIgnoreCase)
            && System.Text.Json.Nodes.JsonNode.DeepEquals(
                System.Text.Json.Nodes.JsonNode.Parse(existing.ManifestJson), System.Text.Json.Nodes.JsonNode.Parse(manifestJson)))
            return false;

        var version = existing.Version;
        var installed = await db.PluginInstallations.AsNoTracking()
            .AnyAsync(installation => installation.RepositoryId == repo.Id && installation.InstalledVersion == version, cancellationToken);
        if (!installed)
        {
            var grants = await db.PluginGrants.AsNoTracking().Where(grant => grant.RepositoryId == repo.Id).ToListAsync(cancellationToken);
            installed = grants.Exists(grant => string.Equals(grant.InstalledVersion, version, StringComparison.Ordinal)
                || string.Equals(grant.PendingUpdateRestorePoint()?.ToVersion, version, StringComparison.Ordinal));
        }

        if (installed)
        {
            var level = RepublishedReleasesWarned.TryAdd((repo.Id, version, digest.ToLowerInvariant()), 0) ? LogLevel.Warning : LogLevel.Debug;
            LogRepublishedInstalledVersion(logger, level, repo.Slug, version);
        }

        return installed;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid RepositoryId, string Version, string Digest), byte>
        RepublishedReleasesWarned = new();

    private async Task SyncOciReleasesAsync(
        PluginRepository repo, HashSet<string> seenVersions, List<string> addedReleases, List<string> indexRefusals,
        List<(string Tag, string Digest)> walkedDigests,
        CancellationToken syncLockLost, CancellationToken cancellationToken)
    {
        var token = repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null;

        var tags = await ociClient.ListTagsAsync(repo.Slug, token, cancellationToken);
        var ordered = tags
            .Select(t => (Tag: t, Parsed: Reeve.Application.Versioning.SemVer.TryParse(t.TrimStart('v', 'V'), out var sv) ? sv : (Reeve.Application.Versioning.SemVer?)null))
            .OrderByDescending(x => x.Parsed.HasValue)
            .ThenByDescending(x => x.Parsed ?? default)
            .Select(x => x.Tag);

        var indexDigests = await Reeve.Infrastructure.Repositories.IndexNamedDigests.ForOciRepositoryAsync(db, repo.OwnerIndexId, "plugin", repo.Slug, cancellationToken);
        if (indexDigests.ListingRefusal is { } listingRefusal)
        {
            indexRefusals.Add(listingRefusal);
            return;
        }

        var invalidTags = new List<(string Tag, string Reason, string Detail)>();
        try
        {
            await WalkOciTagsAsync(repo, token, ordered, indexDigests, invalidTags, seenVersions, addedReleases, indexRefusals, walkedDigests, syncLockLost, cancellationToken);
            await WithdrawReleasesTheIndexDoesNotOfferAsync(repo, indexDigests, cancellationToken);
        }
        finally
        {
            LogInvalidOciTags(repo.Slug, invalidTags);
        }
    }

    private void LogInvalidOciTags(string slug, List<(string Tag, string Reason, string Detail)> invalidTags)
    {
        foreach (var group in invalidTags.GroupBy(item => item.Reason, StringComparer.Ordinal))
        {
            var tags = group.Select(item => item.Tag).ToArray();
            logger.LogWarning("Plugin OCI sync: repo {Slug} skipped {Count} tag(s) with an invalid manifest ({Reason}): {Tags}. {Detail}",
                slug, tags.Length, group.Key, string.Join(", ", tags), group.First().Detail);
        }
    }

    private async Task WalkOciTagsAsync(
        PluginRepository repo, string? token, IEnumerable<string> ordered, Reeve.Infrastructure.Repositories.IndexNamedDigests indexDigests,
        List<(string Tag, string Reason, string Detail)> invalidTags,
        HashSet<string> seenVersions, List<string> addedReleases, List<string> indexRefusals,
        List<(string Tag, string Digest)> walkedDigests,
        CancellationToken syncLockLost, CancellationToken cancellationToken)
    {
        foreach (var tag in ordered)
        {
            if (syncLockLost.IsCancellationRequested) break;

            var version = tag.TrimStart('v', 'V');
            var reference = $"{repo.Slug}:{tag}";

            if (indexDigests.WhyNotOffered(version) is { } notOffered)
            {
                LogPluginOciSyncTagNotOffered(logger, repo.Slug, tag, notOffered);
                continue;
            }

            if (rejectedOciTags.TryGetDigest(repo.Slug, tag, out var rejectedDigest))
            {
                var headDigest = await ociClient.ResolveManifestDigestAsync(reference, token, cancellationToken);
                if (string.Equals(headDigest, rejectedDigest, StringComparison.Ordinal))
                {
                    LogPluginOciSyncTagUnchangedSinceRejected(logger, repo.Slug, tag);
                    continue;
                }
            }

            if (rejectedOciTags.TryGetWalkedDigest(repo.Slug, tag, out var walkedDigest))
            {
                var headDigest = await ociClient.ResolveManifestDigestAsync(reference, token, cancellationToken);
                if (headDigest is not null && string.Equals(headDigest, walkedDigest, StringComparison.Ordinal)
                    && indexDigests.Refusal(version, headDigest) is null
                    && await db.PluginRepositoryReleases.AnyAsync(r => r.RepositoryId == repo.Id && r.Version == version, cancellationToken))
                {
                    LogPluginOciSyncTagUnchangedSinceLastWalk(logger, repo.Slug, tag);
                    seenVersions.Add(version);
                    if (seenVersions.Count >= options.MaxReleasesPerRepo) break;
                    continue;
                }

                rejectedOciTags.ForgetWalked(repo.Slug, tag);
            }

            Reeve.Application.Repositories.OciPluginDescriptor? descriptor = null;
            string manifestJson;
            ManifestDocument manifest;
            try
            {
                descriptor = await ociClient.GetPluginDescriptorAsync(reference, token, cancellationToken);
                if (indexDigests.Refusal(version, descriptor.ManifestDigest) is { } refusal)
                {
                    invalidTags.Add((tag, "index_digest_mismatch", refusal));
                    indexRefusals.Add(refusal);
                    await WithdrawReleaseAsync(repo, version, cancellationToken);
                    continue;
                }
                manifestJson = System.Text.Encoding.UTF8.GetString(descriptor.ConfigBlob);
                PluginManifestLimits.Refuse(manifestJson);
                manifest = ParseManifest(manifestJson, logger);
                RefuseDeclarationProblem(manifest);
                rejectedOciTags.Forget(repo.Slug, tag);

                var layerDigest = descriptor.LayerDigest;
                var existing = await db.PluginRepositoryReleases
                    .FirstOrDefaultAsync(r => r.RepositoryId == repo.Id && r.Version == version, cancellationToken);
                if (existing == null)
                {
                    db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                        Guid.NewGuid(), repo.Id, version, clock.UtcNow, manifestJson,
                        reference, layerDigest, isYanked: false, clock.UtcNow));
                    addedReleases.Add($"{repo.Slug}@{version}");
                }
                else if (!await KeepsInstalledReleaseAsync(repo, existing, manifestJson, layerDigest, cancellationToken))
                {
                    existing.Update(manifestJson, reference, layerDigest, existing.ReleasedAtUtc, isYanked: false);
                }

                if (!string.IsNullOrEmpty(descriptor.ManifestDigest))
                    walkedDigests.Add((tag, descriptor.ManifestDigest));
            }
            catch (PluginInstallFailedException ex)
            {
                LogPluginOciSyncManifestInvalid(logger, repo.Slug, tag, ex.Reason, ex.Message);
                invalidTags.Add((tag, ex.Reason, ex.Message));
                if (!string.IsNullOrEmpty(descriptor?.ManifestDigest))
                    rejectedOciTags.Reject(repo.Slug, tag, descriptor.ManifestDigest);
                continue;
            }
            catch (Reeve.Application.Repositories.OciBlobTooLargeException ex)
            {
                LogPluginOciSyncManifestTooLarge(logger, repo.Slug, tag, ex.Message);
                invalidTags.Add((tag, "manifest_too_large", ex.Message));
                continue;
            }
            catch (Reeve.Application.Repositories.OciPullException ex)
            {
                logger.LogWarning("Plugin OCI sync: repo {Slug} tag {Tag} pull failed ({Msg}); skipping.", repo.Slug, tag, ex.Message);
                continue;
            }

            seenVersions.Add(version);
            if (seenVersions.Count >= options.MaxReleasesPerRepo) break;
        }
    }

    private async Task WithdrawReleasesTheIndexDoesNotOfferAsync(
        PluginRepository repo, Reeve.Infrastructure.Repositories.IndexNamedDigests indexDigests, CancellationToken cancellationToken)
    {
        if (indexDigests.NewestListed is null)
            return;

        var rows = await db.PluginRepositoryReleases.Where(r => r.RepositoryId == repo.Id).ToListAsync(cancellationToken);
        db.PluginRepositoryReleases.RemoveRange(rows.Where(r => !indexDigests.Offers(r.Version)));
    }

    private async Task WithdrawReleaseAsync(PluginRepository repo, string version, CancellationToken cancellationToken)
    {
        var existing = await db.PluginRepositoryReleases
            .FirstOrDefaultAsync(r => r.RepositoryId == repo.Id && r.Version == version, cancellationToken);
        if (existing is not null)
            db.PluginRepositoryReleases.Remove(existing);
    }

    private IPluginProvider ResolveProvider(PluginRepositoryProvider provider) => provider switch
    {
        PluginRepositoryProvider.GitHub => gitHubProvider,
        PluginRepositoryProvider.GitLab => gitLabProvider,
        _ => throw new PluginInstallFailedException("unsupported_provider", $"No IPluginProvider is wired for {provider}."),
    };

    private static string RepoBaseUrl(PluginRepository repo)
    {
        if (repo.Provider != PluginRepositoryProvider.GitLab)
            return $"https://github.com/{repo.Slug}";

        var trimmed = repo.Slug.Trim().Trim('/');
        var firstSlash = trimmed.IndexOf('/');
        var host = firstSlash > 0 ? trimmed[..firstSlash] : trimmed;
        var path = firstSlash > 0 ? trimmed[(firstSlash + 1)..] : string.Empty;
        return $"https://{host}/{path}";
    }

    private static string? CredentialFor(PluginRepository repo, string requestUrl, string? token)
        => Reeve.Infrastructure.Repositories.RepositoryAuthorization.ShouldSendCredentialTo(RepoBaseUrl(repo), requestUrl)
            ? token
            : null;

    private static bool IsWasmModule(string path, out string reason)
    {
        reason = string.Empty;
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> header = stackalloc byte[8];
            var read = fs.ReadAtLeast(header, 8, throwOnEndOfStream: false);
            if (read < 8)
            {
                reason = "file is smaller than the 8-byte WASM preamble";
                return false;
            }

            if (header[0] != 0x00 || header[1] != 0x61 || header[2] != 0x73 || header[3] != 0x6D)
            {
                reason = "missing \\0asm magic header";
                return false;
            }
            if (header[4] != 0x01 || header[5] != 0x00 || header[6] != 0x00 || header[7] != 0x00)
            {
                reason = "unsupported WASM binary version";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    private async Task PutInstalledArtifactAsync(
        PluginRepositoryRelease release, string targetPath, byte[]? ociLayerBlob, CancellationToken cancellationToken)
    {
        var content = ociLayerBlob ?? await File.ReadAllBytesAsync(targetPath, cancellationToken);
        await artifactStore.PutAsync(release.Sha256, content, cancellationToken);
    }

    private async Task<byte[]> DownloadOciTarAndExtractAsync(
        string reference, string sha256Lower, string? token, string targetDir, string expectedEntryPath,
        IReadOnlyList<string>? buildEntries, CancellationToken cancellationToken)
    {
        var bareDigest = sha256Lower.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? sha256Lower["sha256:".Length..] : sha256Lower;
        var layerDigest = "sha256:" + bareDigest;

        byte[] blob;
        try
        {
            blob = await ociClient.PullBlobAsync(reference, layerDigest, token, artifactStore.MaxArtifactBytes, cancellationToken);
        }
        catch (Reeve.Application.Repositories.OciBlobTooLargeException ex)
        {
            throw new PluginArtifactTooLargeException(bareDigest, ex.SizeBytes, ex.MaxBytes);
        }
        catch (Reeve.Application.Repositories.OciPullException ex)
        {
            throw new PluginInstallFailedException("oci_pull_failed", ex.Message);
        }

        bool foundEntrypoint;
        try
        {
            foundEntrypoint = buildEntries is null
                ? await OciTarExtractor.ExtractAsync(blob, targetDir, expectedEntryPath, options.MaxAssetSizeBytes, cancellationToken)
                : await OciTarExtractor.ExtractAsync(blob, targetDir, buildEntries, options.MaxAssetSizeBytes, cancellationToken);
        }
        catch (OciTarExtractionException ex)
        {
            throw new PluginInstallFailedException("invalid_artifact", ex.Message);
        }

        if (!foundEntrypoint)
            throw new PluginInstallFailedException("entrypoint_missing", buildEntries is null
                ? $"Artifact does not contain the declared entrypoint '{Path.GetFileName(expectedEntryPath)}'."
                : $"Artifact does not contain every declared build entry ({string.Join(", ", buildEntries)}).");

        return blob;
    }

    internal static PluginInstallFailedException? RefuseOversizedAsset(
        long totalBytes, long maxAssetSizeBytes, long maxArtifactBytes, string expectedSha256Lower)
    {
        if (totalBytes <= Math.Min(maxAssetSizeBytes, maxArtifactBytes))
            return null;

        return maxArtifactBytes < maxAssetSizeBytes
            ? new PluginArtifactTooLargeException(expectedSha256Lower, totalBytes, maxArtifactBytes)
            : new PluginInstallFailedException("asset_too_large", $"Asset exceeds cap of {maxAssetSizeBytes} bytes.");
    }

    private async Task DownloadAndVerifyAsync(string url, string targetPath, string expectedSha256Lower, IPluginProvider provider, string? token, CancellationToken cancellationToken)
    {
        await using var network = await provider.DownloadAssetAsync(url, token, cancellationToken);
        await using var file = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var storeCap = artifactStore.MaxArtifactBytes;

        var buffer = new byte[64 * 1024];
        long total = 0;
        try
        {
            int read;
            while ((read = await network.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
            {
                total += read;
                if (RefuseOversizedAsset(total, options.MaxAssetSizeBytes, storeCap, expectedSha256Lower) is { } refusal)
                    throw refusal;

                hasher.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            await file.FlushAsync(cancellationToken);
        }
        catch
        {
            try { file.Close(); } catch { }
            TryDelete(targetPath);
            throw;
        }

        var actual = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        if (!string.Equals(actual, expectedSha256Lower, StringComparison.Ordinal))
        {
            try { file.Close(); } catch { }
            TryDelete(targetPath);
            throw new PluginInstallFailedException("sha256_mismatch", $"DLL sha256 mismatch: expected {expectedSha256Lower}, actual {actual}.");
        }
    }

    internal static (IReadOnlyList<string> Codes, IReadOnlyList<string> DeviceTypes, IReadOnlyList<string> Hosts) DeriveEffectiveGrant(
        PluginManifestPermissions requestedCodesAndTypes,
        IReadOnlyList<string>? userGrantedCodes,
        IReadOnlyList<string>? userGrantedDeviceTypes,
        IReadOnlyList<string>? userGrantedHosts = null)
    {
        var requestedCodes = new HashSet<string>(requestedCodesAndTypes.Codes, StringComparer.Ordinal);
        var desiredCodes = userGrantedCodes ?? requestedCodesAndTypes.Codes;
        var codes = desiredCodes
            .Where(requestedCodes.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var requestedTypeNames = PluginDeviceTypeScope.FromNames(requestedCodesAndTypes.DeviceTypeNames).ToNames();
        var requestedTypeSet = new HashSet<string>(requestedTypeNames, StringComparer.Ordinal);
        var desiredTypes = userGrantedDeviceTypes ?? requestedCodesAndTypes.DeviceTypeNames;
        var canonicalDesired = PluginDeviceTypeScope.FromNames(desiredTypes).ToNames();
        var types = requestedTypeSet.Count == 0
            ? canonicalDesired.Distinct(StringComparer.Ordinal).ToList()
            : canonicalDesired.Where(requestedTypeSet.Contains).Distinct(StringComparer.Ordinal).ToList();

        var desiredHosts = userGrantedHosts ?? requestedCodesAndTypes.Hosts;
        var clampedScope = PluginHostScope.Clamp(desiredHosts.ToArray(), requestedCodesAndTypes.Hosts.ToArray());
        var hosts = clampedScope.AllowAnyHost
            ? new List<string> { PluginHostScope.AnyHostToken }
            : clampedScope.Tokens.ToList();

        return (codes, types, hosts);
    }

    private async Task<Reeve.PluginAbstractions.PluginManifestPermissions?> RequestedPermissionsForVersionAsync(
        Guid repositoryId,
        string version,
        CancellationToken cancellationToken)
    {
        var release = await db.PluginRepositoryReleases.AsNoTracking()
            .FirstOrDefaultAsync(r => r.RepositoryId == repositoryId && r.Version == version, cancellationToken);
        if (release is null)
        {
            return null;
        }

        try
        {
            return ParseManifest(release.ManifestJson, logger).Permissions;
        }
        catch (PluginInstallFailedException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<string> MissingRequiredCodes(
        Reeve.PluginAbstractions.PluginManifestPermissions requested,
        IReadOnlyList<string> effectiveCodes)
    {
        var granted = new HashSet<string>(effectiveCodes, StringComparer.Ordinal);
        return requested.RequiredCodes
            .Distinct(StringComparer.Ordinal)
            .Where(c => !granted.Contains(c))
            .ToList();
    }

    internal sealed record ManifestDocument(
        string PluginTypeId,
        string Version,
        string DisplayName,
        string? DllAssetName,
        string Sha256,
        IReadOnlyList<string> Capabilities,
        string? MinBackendVersion,
        string? Signature,
        string? SignedBy,
        Reeve.PluginAbstractions.PluginManifestPermissions Permissions,
        Reeve.PluginAbstractions.PluginLoaderKind Loader = Reeve.PluginAbstractions.PluginLoaderKind.Native,
        string? ModuleAssetName = null,
        string? AbiVersion = null,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? Deployment = null,

        bool PluginTypeIdWasPadded = false,

        IReadOnlyList<Reeve.Application.Versioning.PluginBuildDeclaration>? Builds = null,

        Reeve.PluginHost.Protocol.Plugins.PluginDeclaration? Declared = null,

        string? DeclaredProblem = null);

    private static List<string>? BuildEntries(ManifestDocument manifest) =>
        manifest.Builds?.Select(build => $"{build.TargetFramework}/{manifest.DllAssetName}").ToList();

    internal static string AnomalyDigest(ManifestDocument manifest, string layerDigest) =>
        manifest.Builds is null
            ? manifest.Sha256
            : PluginArtifactStore.TryNormalizeDigest(layerDigest, out var normalized) ? normalized : layerDigest;

    internal static void RefuseBuildsOutsideOci(ManifestDocument manifest, PluginRepositoryProvider provider)
    {
        if (manifest.Builds is not null && provider != PluginRepositoryProvider.Oci)
            throw new PluginInstallFailedException("invalid_build", $"A {provider} release downloads one DLL and cannot declare 'builds'.");
    }

    internal static void RefuseDeclarationProblem(ManifestDocument manifest)
    {
        if (manifest.DeclaredProblem is { } problem)
            throw new PluginInstallFailedException(Catalogue.NativePluginRefusals.InvalidDeclaration, problem);
        if (manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Native && manifest.Declared is null)
            throw new PluginInstallFailedException(
                Catalogue.NativePluginRefusals.DeclarationMissing,
                Catalogue.NativePluginRefusals.DeclarationMissingProblem(manifest.PluginTypeId, manifest.Version));
    }

    internal static bool IsUndeclaredNative(string manifestJson)
    {
        try
        {
            var manifest = ParseManifest(manifestJson);
            return manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Native && manifest.Declared is null;
        }
        catch (PluginInstallFailedException)
        {
            return false;
        }
    }

    private async Task<IReadOnlyList<PluginConfigHostFault>> JudgeNativeDeclarationAsync(
        Guid actorUserId, PluginRepository repo, PluginRepositoryRelease release, ManifestDocument manifest,
        string stagedPath, Reeve.PluginHost.Protocol.Plugins.PluginDeclaration declared, CancellationToken cancellationToken)
    {
        var parts = declared.Parts;

        async Task<PluginInstallFailedException> RefusalAsync(string reason, string problem, string detail)
        {
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, "plugin.install.failed", "PluginRepositoryRelease", release.Id,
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
                Catalogue.NativePluginRefusals.InvalidDeclaration,
                Catalogue.NativePluginRefusals.PartsRefusedProblem(manifest.PluginTypeId, manifest.Version, described.RefusedParts),
                string.Join("; ", described.RefusedParts));
        }

        return PluginConfigHostToken.AnyIn(manifest.Permissions.Hosts)
            ? PluginConfigHostToken.DeclaredFaults(declared.Factory, manifest.PluginTypeId, manifest.Permissions.Hosts)
            : [];
    }

    internal static ManifestDocument ParseManifest(string json, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new PluginInstallFailedException("invalid_manifest", "Manifest payload is empty.");

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException ex) { throw new PluginInstallFailedException("invalid_manifest", $"Manifest JSON is malformed: {ex.Message}", ex); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new PluginInstallFailedException("invalid_manifest", "Manifest root must be an object.");

            string ReadRequiredString(string name)
            {
                if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.String)
                    throw new PluginInstallFailedException("invalid_manifest", $"Manifest field '{name}' is required.");
                var v = el.GetString();
                if (string.IsNullOrWhiteSpace(v))
                    throw new PluginInstallFailedException("invalid_manifest", $"Manifest field '{name}' must not be empty.");
                return v;
            }

            string? ReadOptionalString(string name) =>
                root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

            var declaredPluginTypeId = ReadRequiredString("pluginTypeId");
            var pluginTypeIdWasPadded = Reeve.Application.Plugins.PluginTypeIdRule.IsPadded(declaredPluginTypeId);
            var pluginTypeId = declaredPluginTypeId.Trim();

            var version = ReadRequiredString("version");
            var displayName = ReadRequiredString("displayName");

            var buildsReading = Reeve.Application.Versioning.PluginBuildsReader.Read(json);
            if (buildsReading.InvalidDetail is { } invalidBuilds)
                throw new PluginInstallFailedException("invalid_build", invalidBuilds);
            var declaresBuilds = buildsReading.IsList;
            if (Reeve.Application.Versioning.CompatibilityManifest.FindUnparseableFloor(root) is { } badFloor)
                throw new PluginInstallFailedException("invalid_manifest", $"Manifest field '{badFloor.Field}' ('{badFloor.Value}') is not a valid version.");
            var sha256 = declaresBuilds ? string.Empty : Reeve.Application.Versioning.PluginBuildsReader.NormalizeSha256(ReadRequiredString("sha256"));

            var loader = Reeve.PluginAbstractions.PluginLoaderKind.Native;
            if (root.TryGetProperty("loader", out var loaderEl))
            {
                if (loaderEl.ValueKind != JsonValueKind.String)
                    throw new PluginInstallFailedException("invalid_manifest", "Manifest field 'loader' must be a string. Allowed values: native, wasm.");
                var rawLoader = loaderEl.GetString();
                if (string.IsNullOrWhiteSpace(rawLoader))
                    throw new PluginInstallFailedException("invalid_manifest", "Manifest field 'loader' must not be empty. Allowed values: native, wasm.");
                loader = rawLoader.Trim().ToLowerInvariant() switch
                {
                    "native" => Reeve.PluginAbstractions.PluginLoaderKind.Native,
                    "wasm"   => Reeve.PluginAbstractions.PluginLoaderKind.Wasm,
                    _ => throw new PluginInstallFailedException(
                        "invalid_manifest",
                        $"Manifest field 'loader' has unknown value '{rawLoader}'. Allowed values: native, wasm."),
                };
            }

            var dllAssetName = ReadOptionalString("dllAssetName");
            var moduleAssetName = ReadOptionalString("moduleAssetName");
            var abiVersion = ReadOptionalString("abiVersion");

            if (loader == Reeve.PluginAbstractions.PluginLoaderKind.Native)
            {
                if (string.IsNullOrWhiteSpace(dllAssetName))
                    throw new PluginInstallFailedException("invalid_manifest", "Manifest field 'dllAssetName' is required for loader 'native'.");

                if (!DllAssetNameRegex.IsMatch(dllAssetName))
                    throw new PluginInstallFailedException("invalid_asset_name", $"dllAssetName '{dllAssetName}' does not match required pattern '^[A-Za-z0-9._-]+\\.dll$'.");

                if (moduleAssetName is not null)
                    throw new PluginInstallFailedException("invalid_manifest", "Manifest field 'moduleAssetName' is not allowed for loader 'native'.");

                if (abiVersion is not null)
                    throw new PluginInstallFailedException("invalid_manifest", "Manifest field 'abiVersion' is not allowed for loader 'native'.");
            }
            else
            {
                if (dllAssetName is not null)
                    throw new PluginInstallFailedException("invalid_manifest", "Manifest field 'dllAssetName' is not allowed for loader 'wasm'.");

                if (string.IsNullOrWhiteSpace(moduleAssetName))
                    throw new PluginInstallFailedException("invalid_manifest", "Manifest field 'moduleAssetName' is required for loader 'wasm'.");

                if (!WasmAssetNameRegex.IsMatch(moduleAssetName))
                    throw new PluginInstallFailedException("invalid_asset_name", $"moduleAssetName '{moduleAssetName}' does not match required pattern '^[A-Za-z0-9._-]+\\.wasm$'.");

                if (string.IsNullOrWhiteSpace(abiVersion))
                    throw new PluginInstallFailedException("invalid_manifest", "Manifest field 'abiVersion' is required for loader 'wasm'.");

                if (!Wasm.WasmAbi.IsSupportedAbiVersion(abiVersion))
                    throw new PluginInstallFailedException(
                        "unsupported_abi",
                        $"abiVersion '{abiVersion}' is not supported by this host (current ABI {Wasm.WasmAbi.CurrentAbiVersion}; supported = major {Wasm.WasmAbi.CurrentAbiMajor} only).");
            }

            if (!declaresBuilds && !Sha256Regex.IsMatch(sha256))
                throw new PluginInstallFailedException("invalid_sha256", $"sha256 '{sha256}' is not 64 lowercase hex characters.");

            var capabilities = new List<string>();
            if (root.TryGetProperty("capabilities", out var capsEl) && capsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var cap in capsEl.EnumerateArray())
                {
                    if (cap.ValueKind == JsonValueKind.String)
                    {
                        var s = cap.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) capabilities.Add(s);
                    }
                }
            }

            var signature = ReadOptionalString("signature");
            var signedBy = ReadOptionalString("signedBy");

            var sigErrors = PluginManifestSignatureValidator.ValidateSignatureFields(signature, signedBy);
            if (sigErrors.Count > 0)
                throw new PluginInstallFailedException("invalid_manifest", $"Manifest signature validation failed: {string.Join("; ", sigErrors)}");

            var permissions = ParsePermissions(root);

            Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment = null;
            if (root.TryGetProperty("deployment", out var deploymentEl))
            {
                deployment = Reeve.Workloads.Manifest.DeploymentManifestParser.Parse(deploymentEl, Reeve.Infrastructure.Workloads.Extension.ReeveManifestExtensionValidator.Registered, out var deployErrors);
                if (deployErrors.Count > 0)
                    throw new PluginInstallFailedException(
                        "invalid_manifest",
                        $"Manifest 'deployment' section is invalid: {string.Join("; ", deployErrors.Select(e => e.ToString()))}");
                if (deployment is not null && SecretBearingParameterDefaults(deployment) is { Count: > 0 } secretDefaults)
                    throw new PluginInstallFailedException(
                        "invalid_manifest",
                        "Manifest 'deployment' section declares a parameter default that is a secret reference or ciphertext "
                        + $"({string.Join(", ", secretDefaults)}). Only the operator names a secret; a publisher's default "
                        + "would make the host resolve a secret of the publisher's choosing into the workload.");
            }

            var declaration = PluginManifestDeclaration.Read(root, loader == Reeve.PluginAbstractions.PluginLoaderKind.Native, pluginTypeId);

            return new ManifestDocument(
                pluginTypeId,
                version,
                displayName,
                dllAssetName,
                sha256,
                capabilities,
                ReadOptionalString("minBackendVersion"),
                signature,
                signedBy,
                permissions,
                loader,
                moduleAssetName,
                abiVersion,
                deployment,
                pluginTypeIdWasPadded,
                declaresBuilds ? buildsReading.Builds : null,
                declaration.Declaration,
                declaration.Problem);
        }
    }

    private static Reeve.PluginAbstractions.PluginManifestPermissions ParsePermissions(System.Text.Json.JsonElement root)
    {
        var codes = new List<string>();
        var required = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (root.TryGetProperty("permissions", out var permsEl))
        {
            if (permsEl.ValueKind != System.Text.Json.JsonValueKind.Array)
                throw new PluginInstallFailedException("invalid_manifest", "Manifest field 'permissions' must be an array.");

            var count = 0;
            foreach (var entry in permsEl.EnumerateArray())
            {
                if (++count > MaxPermissionEntries)
                    throw new PluginInstallFailedException("invalid_manifest",
                        $"Manifest field 'permissions' exceeds the maximum of {MaxPermissionEntries} entries.");

                string? code;
                bool isRequired = false;
                switch (entry.ValueKind)
                {
                    case System.Text.Json.JsonValueKind.String:
                        code = entry.GetString();
                        break;
                    case System.Text.Json.JsonValueKind.Object:
                        if (!entry.TryGetProperty("code", out var codeEl) || codeEl.ValueKind != System.Text.Json.JsonValueKind.String)
                            throw new PluginInstallFailedException("invalid_manifest",
                                "Each 'permissions' object entry must have a string 'code'.");
                        code = codeEl.GetString();
                        if (entry.TryGetProperty("required", out var reqEl) && reqEl.ValueKind == System.Text.Json.JsonValueKind.True)
                            isRequired = true;
                        break;
                    default:
                        throw new PluginInstallFailedException("invalid_manifest",
                            "Each 'permissions' entry must be a string or a {code, required} object.");
                }

                if (string.IsNullOrWhiteSpace(code))
                    throw new PluginInstallFailedException("invalid_manifest", "A 'permissions' entry has a blank code.");

                if (!Reeve.PluginAbstractions.PluginPermissions.IsKnown(code))
                    throw new PluginInstallFailedException("invalid_manifest",
                        $"Manifest 'permissions' contains an unknown code '{code}'. Codes are matched case-sensitively against the closed set.");

                if (seen.Add(code))
                {
                    codes.Add(code);
                    if (isRequired) required.Add(code);
                }
                else if (isRequired && !required.Contains(code))
                {
                    required.Add(code);
                }
            }
        }

        var deviceTypeNames = ParseDeviceTypeNames(root);
        var hosts = ParseHostTokens(root);

        if (deviceTypeNames.Count > 0
            && !Reeve.PluginAbstractions.PluginPermissions.DeclaresDeviceScopedCode(codes))
        {
            var deviceScopedNames = string.Join("' or '", Reeve.PluginAbstractions.PluginPermissions.DeviceScopedCodes);
            throw new PluginInstallFailedException("invalid_manifest",
                $"Manifest 'deviceTypes' requires a '{deviceScopedNames}' permission.");
        }

        var hasHostScoped = Reeve.PluginAbstractions.PluginPermissions.DeclaresHostScopedCode(codes);
        var hostScopedNames = string.Join("' or '", Reeve.PluginAbstractions.PluginPermissions.HostScopedCodes);
        if (hosts.Count > 0 && !hasHostScoped)
            throw new PluginInstallFailedException("invalid_manifest", $"Manifest 'hosts' requires the '{hostScopedNames}' permission.");
        if (hasHostScoped && hosts.Count == 0)
            throw new PluginInstallFailedException("invalid_manifest", $"Manifest permission '{hostScopedNames}' requires a non-empty 'hosts' list, or the explicit \"*\" token.");

        return new Reeve.PluginAbstractions.PluginManifestPermissions(codes, required, deviceTypeNames, hosts);
    }

    private static IReadOnlyList<string> ParseDeviceTypeNames(System.Text.Json.JsonElement root)
    {
        if (!root.TryGetProperty("deviceTypes", out var dtEl))
            return Array.Empty<string>();

        if (dtEl.ValueKind != System.Text.Json.JsonValueKind.Array)
            throw new PluginInstallFailedException("invalid_manifest", "Manifest field 'deviceTypes' must be an array.");

        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        foreach (var entry in dtEl.EnumerateArray())
        {
            if (++count > MaxPermissionEntries)
                throw new PluginInstallFailedException("invalid_manifest",
                    $"Manifest field 'deviceTypes' exceeds the maximum of {MaxPermissionEntries} entries.");

            if (entry.ValueKind != System.Text.Json.JsonValueKind.String)
                throw new PluginInstallFailedException("invalid_manifest", "Each 'deviceTypes' entry must be a string.");

            var token = entry.GetString();
            if (!Reeve.PluginAbstractions.PluginDeviceTypeScope.TryParseName(token, out var dt))
                throw new PluginInstallFailedException("invalid_manifest",
                    $"Manifest 'deviceTypes' contains an unknown or non-name device type '{token}'. Use canonical type NAMES (e.g. Climate), not ordinals.");

            if (dt is Reeve.Contracts.Devices.Canonical.DeviceType.Unknown
                or Reeve.Contracts.Devices.Canonical.DeviceType.Coordinator)
            {
                throw new PluginInstallFailedException("invalid_manifest",
                    $"Device type '{dt}' is not scopable and cannot appear in 'deviceTypes'.");
            }

            var canonical = dt.ToString();
            if (seen.Add(canonical)) names.Add(canonical);
        }

        return names;
    }

    private static IReadOnlyList<string> ParseHostTokens(System.Text.Json.JsonElement root)
    {
        if (!root.TryGetProperty("hosts", out var hostsEl)) return Array.Empty<string>();
        if (hostsEl.ValueKind != System.Text.Json.JsonValueKind.Array)
            throw new PluginInstallFailedException("invalid_manifest", "Manifest field 'hosts' must be an array.");
        var tokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sawAnyHostSentinel = false;
        var configModes = new Dictionary<string, Reeve.PluginAbstractions.PluginConfigHostMode>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        foreach (var entry in hostsEl.EnumerateArray())
        {
            if (++count > MaxPermissionEntries)
                throw new PluginInstallFailedException("invalid_manifest", $"Manifest field 'hosts' exceeds the maximum of {MaxPermissionEntries} entries.");
            if (entry.ValueKind != System.Text.Json.JsonValueKind.String)
                throw new PluginInstallFailedException("invalid_manifest", "Each 'hosts' entry must be a string.");
            var token = entry.GetString();
            if (string.IsNullOrWhiteSpace(token))
                throw new PluginInstallFailedException("invalid_manifest", "A 'hosts' entry is blank.");
            token = token.Trim();
            if (token.Contains(','))
                throw new PluginInstallFailedException("invalid_manifest", $"Manifest 'hosts' entry '{token}' must not contain a comma.");
            if (token == Reeve.PluginAbstractions.PluginHostScope.AnyHostToken)
            {
                sawAnyHostSentinel = true;
                if (seen.Add(token)) tokens.Add(token);
                continue;
            }
            if (PluginConfigHostToken.IsConfigToken(token))
            {
                if (!PluginConfigHostToken.TryParse(token, out var configToken, out var fault))
                    throw new PluginInstallFailedException("invalid_manifest", $"Manifest 'hosts': {PluginConfigHostToken.Describe(token, fault)}");
                if (PluginConfigHostToken.ConflictsWith(configModes, configToken))
                    throw new PluginInstallFailedException("invalid_manifest",
                        $"Manifest 'hosts': {PluginConfigHostToken.Describe(token, PluginConfigHostTokenFault.ConflictingModes)}");
                if (!seen.Add(token)) continue;
                if (tokens.Any(t => string.Equals(t, token, StringComparison.OrdinalIgnoreCase)))
                    throw new PluginInstallFailedException("invalid_manifest", $"Manifest 'hosts' names config field token '{token}' twice in different case.");
                tokens.Add(token);
                continue;
            }
            if (PluginHostPatterns.NamesAnAddress(token))
                throw new PluginInstallFailedException("invalid_manifest", $"Manifest 'hosts' entry {PluginHostPatterns.AddressRefusal(token)}");
            if (SsrfHostPattern.TryParse(token) is null)
                throw new PluginInstallFailedException("invalid_manifest", $"Manifest 'hosts' entry '{token}' is not a valid host pattern (expected an exact host, *.example.com, **.example.com, or host:port).");
            if (seen.Add(token)) tokens.Add(token);
        }
        if (sawAnyHostSentinel && tokens.Count > 1)
            throw new PluginInstallFailedException("invalid_manifest", "Manifest 'hosts' may not mix the \"*\" (any-host) token with specific host patterns.");
        return tokens;
    }

    internal async Task<PluginSnapshot?> BuildCandidateSnapshotForVersionAsync(
        Guid repositoryId, string version, CancellationToken cancellationToken, string? previousVerifyingKey = null)
    {
        var release = await db.PluginRepositoryReleases
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.RepositoryId == repositoryId && r.Version == version, cancellationToken);
        if (release is null) return null;

        var repo = await db.PluginRepositories
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);
        if (repo is null) return null;

        ManifestDocument manifest;
        try { manifest = ParseManifest(release.ManifestJson, logger); }
        catch (PluginInstallFailedException) { return null; }

        var candidates = PluginSigningKeyResolver.ThatAccept(
            PluginSigningKeyResolver.ResolveForRepository(repo, await trustedKeysSource.ReadAsync(cancellationToken)),
            manifest.SignedBy);
        var predictedStatus = PredictSignatureStatus(
            Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(release.ManifestJson).Signature, candidates.Count > 0);
        var predictedKey = predictedStatus != SignatureStatus.Verified
            ? null
            : candidates.Any(c => c.PublicKeyEd25519 == previousVerifyingKey)
                ? previousVerifyingKey
                : candidates[0].PublicKeyEd25519;

        var assetName = manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Native
            ? (manifest.DllAssetName ?? string.Empty)
            : (manifest.ModuleAssetName ?? string.Empty);

        return new PluginSnapshot(
            manifest.PluginTypeId,
            assetName,
            manifest.SignedBy,
            predictedStatus,
            predictedKey,
            manifest.Capabilities,
            manifest.Version,
            AnomalyDigest(manifest, release.Sha256),
            manifest.Loader);
    }

    private async Task<PluginSnapshot?> BuildPreviousSnapshotAsync(
        Guid repositoryId, string pluginTypeId, string candidateVersion, CancellationToken cancellationToken)
    {
        var installations = await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken);
        var sourceRepositoryId = PluginInstallationPrecedence.Pick(installations, pluginTypeId)?.RepositoryId ?? repositoryId;
        var repoRoot = Path.Combine(ResolvePluginsRoot(), sourceRepositoryId.ToString("D"));
        if (!Directory.Exists(repoRoot))
            return null;

        return await PreviousSnapshotAsync(repoRoot, pluginTypeId, candidateVersion, installations, logger, cancellationToken);
    }

    private async Task<IReadOnlyList<PluginUpdateAnomaly>> SourceChangeAnomaliesAsync(
        Guid repositoryId, string pluginTypeId, CancellationToken cancellationToken)
    {
        var record = PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.AsNoTracking().ToListAsync(cancellationToken), pluginTypeId);
        if (record is null || record.RepositoryId == repositoryId)
            return [];

        var slugs = await db.PluginRepositories.AsNoTracking()
            .Where(r => r.Id == record.RepositoryId || r.Id == repositoryId)
            .ToDictionaryAsync(r => r.Id, r => r.Slug, cancellationToken);
        return
        [
            new PluginUpdateAnomaly(PluginAnomalyCodes.SourceRepositoryChanged, PluginAnomalySeverity.Critical,
                slugs.GetValueOrDefault(record.RepositoryId) ?? record.RepositoryId.ToString("D"),
                slugs.GetValueOrDefault(repositoryId) ?? repositoryId.ToString("D")),
        ];
    }

    internal static async Task<PluginSnapshot?> PreviousSnapshotAsync(
        string repoRoot, string pluginTypeId, string candidateVersion, IReadOnlyList<PluginInstallation> installations,
        ILogger logger, CancellationToken cancellationToken)
    {
        static bool IsHigher(string candidateA, string currentBest) =>
            AutoUpdateMatcher.TryParse(candidateA, out var a) && AutoUpdateMatcher.TryParse(currentBest, out var b)
                ? AutoUpdateMatcher.Compare(a, b) > 0
                : string.CompareOrdinal(candidateA, currentBest) > 0;

        PluginSnapshot? best = null;
        string? bestVersion = null;
        foreach (var dir in Directory.GetDirectories(repoRoot))
        {
            var version = Path.GetFileName(dir);
            var manifestPath = Path.Combine(dir, InstalledPluginManifest.FileName);
            if (!File.Exists(manifestPath))
                continue;
            ManifestDocument prevManifest;
            try { prevManifest = ParseManifest(await File.ReadAllTextAsync(manifestPath, cancellationToken), logger); }
            catch (PluginInstallFailedException) { continue; }

            if (!string.Equals(prevManifest.PluginTypeId.Trim(), pluginTypeId.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;

            var priorRecord = PluginInstallationPrecedence.Pick(installations, pluginTypeId);
            if (priorRecord is null)
                continue;
            var isCandidate = string.Equals(version, candidateVersion, StringComparison.Ordinal);
            if (isCandidate && !string.Equals(priorRecord.InstalledVersion, candidateVersion, StringComparison.Ordinal))
                continue;

            if (bestVersion is null || IsHigher(version, bestVersion))
            {
                bestVersion = version;
                var prevAsset = prevManifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Native
                    ? (prevManifest.DllAssetName ?? string.Empty)
                    : (prevManifest.ModuleAssetName ?? string.Empty);
                var prevDigest = prevManifest.Builds is null
                    ? prevManifest.Sha256
                    : AnomalyDigest(prevManifest, string.Equals(priorRecord.InstalledVersion, version, StringComparison.Ordinal)
                        ? priorRecord.ArtifactSha256 ?? string.Empty : string.Empty);
                best = new PluginSnapshot(
                    prevManifest.PluginTypeId,
                    prevAsset,
                    prevManifest.SignedBy,
                    priorRecord.SignatureStatus,
                    priorRecord.VerifyingPublicKeyEd25519,
                    prevManifest.Capabilities,
                    prevManifest.Version,
                    prevDigest,
                    prevManifest.Loader);
            }
        }
        return best;
    }

    private static void ValidateSlug(string slug)
    {
        if (string.IsNullOrWhiteSpace(slug) || !SlugRegex.IsMatch(slug))
            throw new ArgumentException($"Slug '{slug}' is not in the form owner/repo.", nameof(slug));
    }

    private static PluginRepositoryProvider ParseProvider(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return PluginRepositoryProvider.GitHub;
        return Enum.TryParse<PluginRepositoryProvider>(provider, ignoreCase: true, out var p)
            ? p
            : throw new ArgumentException($"Unsupported plugin repository provider '{provider}'.", nameof(provider));
    }

    private void ValidateOciReference(string slug)
    {
        if (!Reeve.Application.Repositories.OciReference.TryParse($"{slug}:latest", out var oci))
            throw new ArgumentException($"'{slug}' is not a valid OCI reference (expected registry-host/repository).", nameof(slug));
        if (!hostPolicy.IsHostAllowed(oci.Host))
            throw new ArgumentException($"OCI registry host '{oci.Host}' is not on the allowlist (Repositories:AllowedHosts).", nameof(slug));
    }

    private void ValidateGitLabSlug(string slug)
    {
        var trimmed = (slug ?? string.Empty).Trim().Trim('/');
        var firstSlash = trimmed.IndexOf('/');
        if (firstSlash <= 0)
            throw new ArgumentException($"GitLab slug '{slug}' must be host/group/project.", nameof(slug));
        var host = trimmed[..firstSlash];
        var projectPath = trimmed[(firstSlash + 1)..];
        if (!host.Contains('.') || !projectPath.Contains('/'))
            throw new ArgumentException($"GitLab slug '{slug}' must be host/group/project.", nameof(slug));
        if (!hostPolicy.IsHostAllowed(host))
            throw new ArgumentException($"GitLab host '{host}' is not on the allowlist (Repositories:AllowedHosts).", nameof(slug));
    }

    public int TryDeleteInstalledArtifact(string pluginTypeId) =>
        TryDeleteInstalledArtifactsByType(
            options,
            pluginTypeId,
            (dir, ex) =>
            {
                if (ex is null)
                {
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
                        LogPluginUninstallDeletedDiskArtifact(logger, dir, loggedPluginTypeId);
                    }
                }
                else
                    logger.LogWarning(
                        ex,
                        "Plugin uninstall: failed to delete on-disk artifact directory '{Dir}' for plugin type '{PluginTypeId}'; a boot rescan/reconcile may re-register it until the directory is removed.",
                        dir, LogValue.Safe(pluginTypeId));
            });

    public int TryDeleteInstalledArtifactsBefore(string pluginTypeId, DateTimeOffset artifactAgeCutoffUtc)
    {
        return TryDeleteInstalledArtifactsBefore(options, pluginTypeId, artifactAgeCutoffUtc, logger);
    }

    internal static int TryDeleteInstalledArtifactsBefore(
        PluginsOptions options, string pluginTypeId, DateTimeOffset artifactAgeCutoffUtc,
        ILogger? logger = null)
    {
        var root = PluginOrphanArtifactBootReporter.NormalizeRoot(ResolveInstallRoot(options));
        var bundledRoot = PluginOrphanArtifactBootReporter.NormalizeRoot(ResolveLoadRoots(options)[0]);
        if (PluginOrphanArtifactBootReporter.RootsOverlap(root, bundledRoot))
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Information))
            {
                var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
                LogUninstallSweepRootsOverlap(logger, root, bundledRoot, loggedPluginTypeId);
            }

            return -1;
        }

        var matching = InstalledPluginManifest.ScanInstallRoot(root)
            .Where(manifest => string.Equals(manifest.PluginTypeId.Trim(), pluginTypeId.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var tooNew = matching.FirstOrDefault(manifest => Directory.Exists(manifest.DirectoryPath)
            && LatestArtifactPathWriteUtc(manifest) > artifactAgeCutoffUtc.UtcDateTime);
        if (tooNew is not null)
        {
            if (logger is not null && logger.IsEnabled(LogLevel.Information))
            {
                var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
                LogUninstallSweepArtifactTooNew(logger, tooNew.DirectoryPath, loggedPluginTypeId, artifactAgeCutoffUtc);
            }

            return -1;
        }

        var deleted = 0;
        foreach (var manifest in matching)
        {
            if (!Directory.Exists(manifest.DirectoryPath))
                continue;
            try
            {
                Directory.Delete(manifest.DirectoryPath, recursive: true);
                deleted++;
                if (logger is not null && logger.IsEnabled(LogLevel.Information))
                {
                    var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
                    LogPluginUninstallDeletedDiskArtifact(logger, manifest.DirectoryPath, loggedPluginTypeId);
                }

            }
            catch (Exception ex)
            {
                if (logger is not null && logger.IsEnabled(LogLevel.Warning))
                {
                    var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
                    LogPluginUninstallDeleteDiskArtifactFailed(logger, ex, manifest.DirectoryPath, loggedPluginTypeId);
                }

                throw;
            }
        }

        return deleted;
    }

    private static DateTime LatestArtifactPathWriteUtc(InstalledPluginManifest manifest)
    {
        var directoryTime = Directory.GetLastWriteTimeUtc(manifest.DirectoryPath);
        var manifestPath = Path.Combine(manifest.DirectoryPath, InstalledPluginManifest.FileName);
        var manifestTime = File.Exists(manifestPath) ? File.GetLastWriteTimeUtc(manifestPath) : DateTime.MinValue;
        return directoryTime > manifestTime ? directoryTime : manifestTime;
    }

    internal static int TryDeleteInstalledArtifactsByType(
        PluginsOptions options, string pluginTypeId, Action<string, Exception?>? onResult)
    {
        if (string.IsNullOrWhiteSpace(pluginTypeId))
            return 0;

        var wanted = pluginTypeId.Trim();

        var root = Path.GetFullPath(ResolveInstallRoot(options));

        var deleted = 0;
        foreach (var manifest in InstalledPluginManifest.ScanInstallRoot(root))
        {
            if (!string.Equals(manifest.PluginTypeId.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                if (Directory.Exists(manifest.DirectoryPath))
                {
                    Directory.Delete(manifest.DirectoryPath, recursive: true);
                    deleted++;
                    onResult?.Invoke(manifest.DirectoryPath, null);
                }
            }
            catch (Exception ex)
            {
                onResult?.Invoke(manifest.DirectoryPath, ex);
            }
        }

        return deleted;
    }

    private string ResolvePluginsRoot() => ResolveInstallRoot(options);

    public async Task<string> EnsureArtifactPresentAsync(Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        var repo = await db.PluginRepositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);

        var installation = await ReadArtifactRecordAsync(repositoryId, version, cancellationToken);
        if (installation is not null
            && await TryEnsureFromObjectStorageAsync(repositoryId, version, repo, installation, cancellationToken) is { } storedDir)
        {
            return storedDir;
        }

        if (repo is null)
            throw new PluginInstallFailedException("repository_not_found", $"Plugin repository '{repositoryId}' was not found.");
        var release = await db.PluginRepositoryReleases
            .FirstOrDefaultAsync(r => r.RepositoryId == repositoryId && r.Version == version, cancellationToken)
            ?? throw new PluginInstallFailedException("release_not_found", $"Release '{version}' not found for repository '{repo.Slug}'.");

        var manifest = ParseManifest(release.ManifestJson, logger);
        var isWasm = manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Wasm;
        var entryAssetName = isWasm ? manifest.ModuleAssetName! : manifest.DllAssetName!;
        var targetDir = Path.Combine(ResolvePluginsRoot(), repositoryId.ToString("D"), version);
        var targetPath = manifest.Builds is null ? EntryPathIn(release.ManifestJson, targetDir, entryAssetName) : targetDir;

        if (IsPresentOnDisk(manifest, targetDir, targetPath, installation?.ArtifactSha256, installation?.ArtifactManifestJson))
            return targetDir;

        if (installation is { ArtifactSha256: { Length: > 0 } installedDigest }
            && !string.Equals(installedDigest, release.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogError(
                "Plugin re-pull: repository {Slug} now serves digest {ServedDigest} for version {Version}, but this version was installed as {InstalledDigest}; this replica does not pull it and keeps only the files it already holds, if any; install the version again to replace them.",
                repo.Slug, release.Sha256, version, installedDigest);
            throw new PluginInstallFailedException(InstalledDigestChangedReason,
                $"Release '{version}' of '{repo.Slug}' now names artifact {release.Sha256}, not the {installedDigest} that was installed. "
                + "The replica does not pull different bytes under an installed version; install the version again to accept them.");
        }

        using var staging = PluginLayerStaging.Create(PluginLayerStaging.ResolveRoot(options));
        var stagedPath = manifest.Builds is null ? Path.Combine(staging.Directory, Path.GetFileName(targetPath)) : staging.Directory;

        byte[]? ociLayerBlob = null;
        if (repo.Provider == PluginRepositoryProvider.Oci)
        {
            var token = repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null;
            ociLayerBlob = await DownloadOciTarAndExtractAsync(release.AssetDownloadUrl, release.Sha256, token, staging.Directory, stagedPath, BuildEntries(manifest), cancellationToken);
        }
        else
        {
            var provider = ResolveProvider(repo.Provider);
            var token = repo.CredentialId is Guid credId ? await credentialStore.GetTokenAsync(credId, cancellationToken) : null;
            var assetToken = CredentialFor(repo, release.AssetDownloadUrl, token);
            await DownloadAndVerifyAsync(release.AssetDownloadUrl, stagedPath, release.Sha256, provider, assetToken, cancellationToken);
        }

        var candidates = PluginSigningKeyResolver.ResolveForRepository(repo, await trustedKeysSource.ReadAsync(cancellationToken));
        VerifyStagedArtifact(manifest, release.ManifestJson, staging.Directory, stagedPath, candidates);
        VerifyRePulledSignatureOrThrow(
            stagedPath,
            isWasm,
            Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(release.ManifestJson).Signature,
            manifest.SignedBy,
            candidates,
            options.RequireSignatureWasm);

        await File.WriteAllTextAsync(
            Path.Combine(staging.Directory, InstalledPluginManifest.FileName), release.ManifestJson, cancellationToken);
        await PluginArtifactDigestMarker.WriteAsync(staging.Directory, release.Sha256, cancellationToken);
        staging.Promote(targetDir);
        TrySetRestrictivePosixPermissions(targetDir);

        await TryRepopulateStoredArtifactAsync(release, targetPath, ociLayerBlob, cancellationToken);
        return targetDir;
    }

    private static bool IsPresentOnDisk(
        ManifestDocument manifest, string targetDir, string targetPath, string? recordedDigest, string? recordedManifestJson) =>
        File.Exists(Path.Combine(targetDir, InstalledPluginManifest.FileName))
        && PluginArtifactDigestMarker.MatchesOrAdopt(targetDir, recordedDigest, recordedManifestJson)
        && (manifest.Builds is null
            ? File.Exists(targetPath)
            : BuildEntries(manifest)!.All(entry => File.Exists(Path.Combine(targetDir, entry))));

    internal static VerifiedBuilds? VerifyStagedArtifact(
        ManifestDocument manifest, string manifestJson, string stagingDirectory, string stagedPath,
        IReadOnlyList<SigningKeyCandidate> candidates)
    {
        if (manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Wasm)
        {
            PluginBuildVerifier.RefuseNestedManifests(stagingDirectory);
            if (!IsWasmModule(stagedPath, out var wasmReason))
                throw new PluginInstallFailedException("invalid_module",
                    $"Asset '{manifest.ModuleAssetName}' is not a valid WebAssembly module ({wasmReason}).");
            return null;
        }

        return PluginBuildVerifier.Verify(manifestJson, stagingDirectory, manifest.DllAssetName!, manifest.SignedBy, candidates);
    }

    private async Task<PluginInstallation?> ReadArtifactRecordAsync(
        Guid repositoryId, string version, CancellationToken cancellationToken)
    {
        var wanted = version?.Trim() ?? string.Empty;
        return await db.PluginInstallations
            .AsNoTracking()
            .Where(i => i.RepositoryId == repositoryId && i.InstalledVersion == wanted)
            .OrderByDescending(i => i.UpdatedAtUtc)
            .ThenBy(i => i.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<string?> TryEnsureFromObjectStorageAsync(
        Guid repositoryId, string version, PluginRepository? repo,
        PluginInstallation installation, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(installation.ArtifactSha256)
            || string.IsNullOrWhiteSpace(installation.ArtifactManifestJson))
            return null;

        ManifestDocument manifest;
        try
        {
            manifest = ParseManifest(installation.ArtifactManifestJson, logger);
        }
        catch (PluginInstallFailedException ex)
        {
            logger.LogWarning(
                "Plugin artifact store: the manifest recorded for repository {RepositoryId} version {Version} is unusable ({Reason}); falling back to the repository. {Detail}",
                repositoryId, version, ex.Reason, ex.Message);
            return null;
        }

        var isWasm = manifest.Loader == Reeve.PluginAbstractions.PluginLoaderKind.Wasm;
        var entryAssetName = isWasm ? manifest.ModuleAssetName! : manifest.DllAssetName!;
        var targetDir = Path.Combine(ResolvePluginsRoot(), repositoryId.ToString("D"), version);
        var targetPath = manifest.Builds is null ? EntryPathIn(installation.ArtifactManifestJson, targetDir, entryAssetName) : targetDir;

        if (IsPresentOnDisk(manifest, targetDir, targetPath, installation.ArtifactSha256, installation.ArtifactManifestJson))
            return targetDir;

        byte[]? content;
        try
        {
            content = await artifactStore.GetAsync(installation.ArtifactSha256, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Plugin artifact store: reading the stored artifact for repository {RepositoryId} version {Version} failed; falling back to the repository.",
                repositoryId, version);
            return null;
        }

        if (content is null)
            return null;

        var actualDigest = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        if (!string.Equals(actualDigest, installation.ArtifactSha256, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "Plugin artifact store: the object stored for repository {RepositoryId} version {Version} hashes to {ActualDigest}, not the recorded {ExpectedDigest}; falling back to the repository.",
                repositoryId, version, actualDigest, installation.ArtifactSha256);
            return null;
        }

        using var staging = PluginLayerStaging.Create(PluginLayerStaging.ResolveRoot(options));
        var stagedPath = manifest.Builds is null ? Path.Combine(staging.Directory, Path.GetFileName(targetPath)) : staging.Directory;

        if (!await TryMaterializeStoredArtifactAsync(
                content, actualDigest, manifest, staging.Directory, stagedPath, entryAssetName, cancellationToken))
            return null;

        var candidates = repo is null ? [] : PluginSigningKeyResolver.ResolveForRepository(repo, await trustedKeysSource.ReadAsync(cancellationToken));
        try
        {
            VerifyStagedArtifact(manifest, installation.ArtifactManifestJson, staging.Directory, stagedPath, candidates);
        }
        catch (PluginInstallFailedException ex)
        {
            logger.LogWarning(
                "Plugin artifact store: the object stored for repository {RepositoryId} version {Version} fails the install checks ({Reason}); falling back to the repository. {Detail}",
                repositoryId, version, ex.Reason, ex.Message);
            return null;
        }

        if (repo is not null)
        {
            VerifyRePulledSignatureOrThrow(
                stagedPath,
                isWasm,
                Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(installation.ArtifactManifestJson).Signature,
                manifest.SignedBy,
                candidates,
                options.RequireSignatureWasm);
        }
        else
        {
            VerifyStoredArtifactVerdictOrThrow(stagedPath, isWasm, installation.SignatureStatus, options.RequireSignatureWasm);
        }

        await File.WriteAllTextAsync(
            Path.Combine(staging.Directory, InstalledPluginManifest.FileName), installation.ArtifactManifestJson, cancellationToken);
        await PluginArtifactDigestMarker.WriteAsync(staging.Directory, installation.ArtifactSha256, cancellationToken);
        staging.Promote(targetDir);
        TrySetRestrictivePosixPermissions(targetDir);
        return targetDir;
    }

    private async Task<bool> TryMaterializeStoredArtifactAsync(
        byte[] content, string digest, ManifestDocument manifest, string targetDir, string targetPath,
        string entryAssetName, CancellationToken cancellationToken)
    {
        if (manifest.Builds is null && string.Equals(digest, manifest.Sha256, StringComparison.Ordinal))
        {
            await File.WriteAllBytesAsync(targetPath, content, cancellationToken);
            return true;
        }

        try
        {
            return BuildEntries(manifest) is { } buildEntries
                ? await OciTarExtractor.ExtractAsync(content, targetDir, buildEntries, options.MaxAssetSizeBytes, cancellationToken)
                : await OciTarExtractor.ExtractAsync(content, targetDir, targetPath, options.MaxAssetSizeBytes, cancellationToken);
        }
        catch (OciTarExtractionException ex)
        {
            logger.LogWarning(ex, "Plugin artifact store: the stored artifact could not be extracted into '{TargetDir}'.", targetDir);
            return false;
        }
    }

    internal static void VerifyStoredArtifactVerdictOrThrow(
        string targetPath, bool isWasm, SignatureStatus recordedStatus, bool requireSignatureWasm)
    {
        if (!isWasm || !requireSignatureWasm || recordedStatus == SignatureStatus.Verified)
            return;

        TryDelete(targetPath);
        throw new PluginInstallFailedException(
            recordedStatus == SignatureStatus.VerificationFailed
                ? "signature_required"
                : "signature_" + PluginSignatureVerifier.KeyNotConfigured,
            $"The stored WASM artifact was recorded as {recordedStatus} when it was installed, and its repository no longer exists, "
            + "so no signing key can be resolved to verify it now. Plugins:RequireSignatureWasm is enabled.");
    }

    private async Task TryRepopulateStoredArtifactAsync(
        PluginRepositoryRelease release, string targetPath, byte[]? ociLayerBlob, CancellationToken cancellationToken)
    {
        try
        {
            await PutInstalledArtifactAsync(release, targetPath, ociLayerBlob, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Plugin artifact store: could not re-populate the cluster's copy of release {Version} ({Digest}); this replica keeps the artifact it re-pulled, and the next one re-pulls too.",
                release.Version, release.Sha256);
        }
    }

    internal static (SignatureVerificationResult Result, bool Blocks) ResolveInstallSignature(
        string artifactPath,
        bool isWasm,
        string? manifestSignature,
        string? manifestSignedBy,
        IReadOnlyList<SigningKeyCandidate> candidates,
        bool requireSignature,
        bool requireSignatureWasm)
    {
        var result = isWasm
            ? PluginSignatureVerifier.Verify(artifactPath, manifestSignature, manifestSignedBy, candidates)
            : PluginSignatureVerifier.VerifyBuild(artifactPath, manifestSignature, manifestSignedBy, candidates);

        var required = isWasm ? requireSignatureWasm : requireSignature;
        return (result, required && result.Status != SignatureStatus.Verified);
    }

    internal static SignatureStatus PredictSignatureStatus(
        string? manifestSignature, bool hasCandidateKey) =>
        !string.IsNullOrEmpty(manifestSignature) && hasCandidateKey
            ? SignatureStatus.Verified
            : SignatureStatus.Unsigned;

    internal static void VerifyRePulledSignatureOrThrow(
        string targetPath,
        bool isWasm,
        string? manifestSignature,
        string? manifestSignedBy,
        IReadOnlyList<SigningKeyCandidate> candidates,
        bool requireSignatureWasm)
    {
        if (!isWasm || !requireSignatureWasm)
            return;

        var sigResult = PluginSignatureVerifier.Verify(
            targetPath,
            manifestSignature,
            manifestSignedBy,
            candidates);

        if (sigResult.Status != SignatureStatus.Verified)
        {
            TryDelete(targetPath);
            var reason = sigResult.Reason ?? "signature_required";
            throw new PluginInstallFailedException(
                PluginSignatureVerifier.JudgesArtifact(sigResult.Reason) ? "signature_required" : $"signature_{sigResult.Reason}",
                $"Re-pulled WASM artifact signature verification failed ({reason}). Plugins:RequireSignatureWasm is enabled.");
        }
    }

    public static string ResolveInstallRoot(PluginsOptions options)
    {
        var custom = options.CustomPluginsDirectory;
        var configured = !string.IsNullOrWhiteSpace(custom)
            ? custom!
            : (string.IsNullOrWhiteSpace(options.PluginsDirectory) ? "plugins" : options.PluginsDirectory);

        return Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(AppContext.BaseDirectory, configured);
    }

    public static IReadOnlyList<string> ResolveLoadRoots(PluginsOptions options)
    {
        static string Resolve(string dir) => Path.IsPathRooted(dir)
            ? dir
            : Path.Combine(AppContext.BaseDirectory, dir);

        var bundled = string.IsNullOrWhiteSpace(options.PluginsDirectory) ? "plugins" : options.PluginsDirectory;
        var roots = new List<string> { Resolve(bundled) };
        if (!string.IsNullOrWhiteSpace(options.CustomPluginsDirectory))
            roots.Add(Resolve(options.CustomPluginsDirectory!));
        return roots;
    }

    private static void TrySetRestrictivePosixPermissions(string directory)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try
            {
                var parent = Directory.GetParent(directory)?.FullName;
                if (parent != null && Directory.Exists(parent))
                {
                    File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch
            {
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static PluginRepositoryDto MapRepoToDto(
        PluginRepository repo, TrustedKeysConfig trusted) =>
        new(repo.Id, repo.Slug, repo.DisplayName, repo.Description, repo.IsEnabled,
            repo.Provider.ToString(), repo.LastSyncedAtUtc, repo.LastSyncError,
            repo.CreatedByUserId, repo.CreatedAtUtc,
            repo.PublicKeyEd25519, repo.SignedByIdentifier, repo.CredentialId, repo.OwnerIndexId,
            repo.ProposedPublicKeyEd25519, repo.ProposedSignedByIdentifier,
            repo.ProposedByIndexId, repo.ProposedAtUtc,
            repo.SigningKeyState.ToString(),
            PluginSigningKeyFingerprint.Compute(repo.PublicKeyEd25519),
            PluginSigningKeyFingerprint.Compute(repo.ProposedPublicKeyEd25519),
            repo.ProposedPublicKeyEd25519 is not null
                && trusted.Trusted.Any(k => string.Equals(k.PublicKeyEd25519, repo.ProposedPublicKeyEd25519, StringComparison.Ordinal)),
            trusted.Trusted.Count);

    private static PluginRepositoryReleaseDto MapReleaseToDto(PluginRepositoryRelease r) =>
        new(r.Id, r.RepositoryId, r.Version, r.ReleasedAtUtc, r.ManifestJson,
            r.AssetDownloadUrl, r.Sha256, r.IsYanked, r.CreatedAtUtc);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin install: WASM plugin at {Version} is registered; an instance failed to start in that version's own code ({Reason}). Its health shows the fault, and the replica retries the start.")]
    private static partial void LogPluginInstallWASMPluginRegistered(ILogger logger, string version, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Auto-update of {PluginTypeId} to {Version} parked for approval ({Park}, {ReasonCount} reason(s), review built: {Reviewed}).")]
    private static partial void LogAutoUpdateParkedApprovalReason(ILogger logger, string pluginTypeId, string version, Reeve.Infrastructure.Workloads.Update.WorkloadAutoUpdateParkOutcome park, int reasonCount, bool reviewed);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Installed release '{Version}' of repository {RepositoryId} has an unreadable manifest; the install-time feasibility gate has no previous side and stands down.")]
    private static partial void LogInstalledReleaseRepositoryHasUnreadable(ILogger logger, Exception exception, string version, Guid repositoryId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Re-seeded the reserved network parameter(s) {Keys} of this update from the instance's stored resolved parameters — the submission omitted them, and re-resolving them from the author declaration would have moved the workload off the network the operator chose.")]
    private static partial void LogReSeededReservedNetworkParameter(ILogger logger, string keys);

    [LoggerMessage(Level = LogLevel.Information, Message = "Carried forward {Key} from the instance's stored resolved parameters.")]
    private static partial void LogCarriedForwardInstanceSStored(ILogger logger, string key);

    [LoggerMessage(Level = LogLevel.Information, Message = "Carried forward {Key}=true from the instance's stored resolved parameters.")]
    private static partial void LogCarriedForwardTrueInstanceS(ILogger logger, string key);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin install: native plugin at {Version} is registered; instance {InstanceId} failed in that version's own code ({Reason}). Its health shows the fault, and the replica retries the start.")]
    private static partial void LogPluginInstallNativePluginRegistered(ILogger logger, string version, string instanceId, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin sync: another worker holds {LockKey}; waiting to run this pass after it.")]
    private static partial void LogPluginSyncLockHeldWaiting(ILogger logger, string lockKey);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin sync: another worker holds {LockKey}; skipping.")]
    private static partial void LogPluginSyncLockHeldSkipping(ILogger logger, string lockKey);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin sync: {LockKey} was lost; the next trigger redoes the pass.")]
    private static partial void LogPluginSyncLostNextTrigger(ILogger logger, string lockKey);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} waiting with {Version} — {Split}")]
    private static partial void LogPluginAutoUpdateSubscriptionWaitingForHostBuild(ILogger logger, Guid subId, string version, string split);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} skipping {Version} — {Refusal}")]
    private static partial void LogPluginAutoUpdateSubscriptionSkipping(ILogger logger, Guid subId, string version, string refusal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} waiting for the update to {Rolling} before {Version}")]
    private static partial void LogPluginAutoUpdateSubscriptionWaitingForRollingUpdate(ILogger logger, Guid subId, string rolling, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} stopped at a step boundary; the next pass resumes it.")]
    private static partial void LogPluginAutoUpdateSubscriptionStopped(ILogger logger, Exception exception, Guid subId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} parked {Version}; the install reported {Anomalies}.")]
    private static partial void LogPluginAutoUpdateSubscriptionParked(ILogger logger, Guid subId, string version, string anomalies);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin auto-update: subscription {SubId} takes {Compatible}; {Held} waits — {Detail}")]
    private static partial void LogPluginAutoUpdateSubscriptionTakes(ILogger logger, Guid subId, string compatible, string held, string detail);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deployment-bearing update of {PluginTypeId} to {Version} routed through the update orchestrator (instance {InstanceId}, auto={Auto}) — outcome {Outcome}, intent {IntentId}. InstalledVersion NOT bumped here; the orchestrator commits it at SwappingModule.")]
    private static partial void LogDeploymentBearingUpdateRoutedThrough(ILogger logger, string pluginTypeId, string version, Guid instanceId, bool auto, Reeve.Workloads.Abstractions.Update.WorkloadUpdateInitiationOutcome outcome, Guid? intentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin install: hot-registering native type '{PluginTypeId}' was cancelled; the type will appear after the next backend restart.")]
    private static partial void LogPluginInstallHotRegisteringNative(ILogger logger, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Signing-key revalidation: plugins root for repository {RepoId} is unreadable; skipping.")]
    private static partial void LogSigningKeyRevalidationPluginsRoot(ILogger logger, Exception exception, Guid repoId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin sync: repo {Slug} stopped before saving its walk, its lock was lost.")]
    private static partial void LogPluginSyncRepoStoppedBefore(ILogger logger, string slug);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin sync: repo {Slug} synced in {Ms}ms; releases {Before}→{After}.")]
    private static partial void LogPluginSyncRepoSyncedMs(ILogger logger, string slug, double ms, int before, int after);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin OCI sync: repo {Slug} tag {Tag}: {Reason}")]
    private static partial void LogPluginOciSyncTagNotOffered(ILogger logger, string slug, string tag, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin OCI sync: repo {Slug} tag {Tag} unchanged since it was rejected; skipping.")]
    private static partial void LogPluginOciSyncTagUnchangedSinceRejected(ILogger logger, string slug, string tag);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin OCI sync: repo {Slug} tag {Tag} unchanged since the last walk; keeping its release.")]
    private static partial void LogPluginOciSyncTagUnchangedSinceLastWalk(ILogger logger, string slug, string tag);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin OCI sync: repo {Slug} tag {Tag} manifest invalid ({Reason}): {Detail} Skipping.")]
    private static partial void LogPluginOciSyncManifestInvalid(ILogger logger, string slug, string tag, string reason, string detail);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Plugin OCI sync: repo {Slug} tag {Tag} manifest too large: {Detail} Skipping.")]
    private static partial void LogPluginOciSyncManifestTooLarge(ILogger logger, string slug, string tag, string detail);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin uninstall: deleted on-disk artifact directory '{Dir}' for evicted plugin type '{PluginTypeId}'.")]
    private static partial void LogPluginUninstallDeletedDiskArtifact(ILogger logger, string dir, string pluginTypeId);

    [LoggerMessage(Message = "Plugin sync: repo {Slug} republished installed version {Version} with different content; the release keeps the manifest and artifact it was installed with. Publish a new version to change it.")]
    private static partial void LogRepublishedInstalledVersion(ILogger logger, LogLevel level, string slug, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin uninstall sweep: install root '{InstallRoot}' overlaps bundled root '{BundledRoot}'; preserving artifacts for '{PluginTypeId}'.")]
    private static partial void LogUninstallSweepRootsOverlap(ILogger logger, string installRoot, string bundledRoot, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin uninstall sweep: preserving '{Directory}' for '{PluginTypeId}' because its artifact timestamp is newer than the uninstall safety cutoff '{CutoffUtc}'.")]
    private static partial void LogUninstallSweepArtifactTooNew(ILogger logger, string directory, string pluginTypeId, DateTimeOffset cutoffUtc);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plugin uninstall: failed to delete on-disk artifact directory '{Dir}' for plugin type '{PluginTypeId}'.")]
    private static partial void LogPluginUninstallDeleteDiskArtifactFailed(ILogger logger, Exception exception, string dir, string pluginTypeId);
}
