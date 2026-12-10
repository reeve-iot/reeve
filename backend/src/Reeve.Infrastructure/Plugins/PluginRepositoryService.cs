using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginRepositoryService : IPluginRepositoryService, IPluginArtifactRePull, IPluginInstalledArtifactDeleter,
    IInstalledSignatureRevalidator, IPluginStoredArtifactPopulator
{
    internal const string RepositoryReleaseEntityType = "PluginRepositoryRelease";

    internal const string InstallFailedAction = "plugin.install.failed";

    internal const string PluginInstanceEntityType = "PluginInstance";

    internal const string PluginRepositoryEntityType = "PluginRepository";

    internal const string RepositoryNotFoundCode = "repository_not_found";

    internal const string InvalidManifestCode = "invalid_manifest";

    internal const string SignatureRequiredCode = "signature_required";

    internal const string DeploymentInfeasibleReason = "workload_deployment_infeasible";

    internal const string WorkloadUpdateRefusedReason = "workload_update_refused";

    internal const string UpdateAlreadyInProgressReason = "update_already_in_progress";

    internal const string InstalledDigestChangedReason = "installed_digest_changed";

    internal const string InstallInProgressReason = PluginInstallFailedException.InstallInProgressReason;

    internal const string UpdateStalledReason = "update_stalled";

    internal const string InstanceDeletedReason = PluginInstallFailedException.InstanceDeletedReason;

    internal const string NetworkAttachmentRefusedReason = "workload_network_attachment_refused";

    internal const string WorkloadParameterValueInvalidReason = "workload_parameter_value_invalid";

    internal const string BlockDeclarationRefusedReason = Catalogue.NativePluginRefusals.BlockDeclarationRefused;

    internal const string ComponentImageRefusal = "image.component is not accepted; pin the image with image.ref and image.digest.";

    private readonly InstalledSignatureRevalidation signatureRevalidation;
    private readonly PluginArtifactDownloader downloader;
    private readonly PluginInstallLocks locks;
    private readonly PluginInstallWorkloadGates workloadGates;
    private readonly PluginUpdateSnapshots snapshots;
    private readonly PluginWorkloadUpdateStager stager;
    private readonly PluginReleaseInstaller installer;
    private readonly PluginInstallCounts installCounts;
    private readonly PluginAutoUpdateProcessor autoUpdates;
    private readonly PluginRepositorySynchronizer synchronizer;
    private readonly PluginRepositoryAdministration repositories;
    private readonly TrustedSigningKeyAdministration trustedKeys;
    private readonly PluginArtifactRePuller rePuller;
    private readonly PluginsOptions options;
    private readonly ILogger<PluginRepositoryService> logger;

    public PluginRepositoryService(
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
        TimeProvider? timeProvider = null)
    {
        this.logger = logger;
        options = pluginsOptions.Value;
        var time = timeProvider ?? TimeProvider.System;
        var installGate = pluginInstallGate;
        InstallGate = pluginInstallGate;
        signatureRevalidation = new InstalledSignatureRevalidation(
            db, trustedKeysSource, logger, hostRuntime, options);
        downloader = new PluginArtifactDownloader(
            gitHubProvider, gitLabProvider, ociClient, artifactStore, options);
        locks = new PluginInstallLocks(
            db, lockProvider, logger, options);
        workloadGates = new PluginInstallWorkloadGates(
            db, consentStore, auditWriter, workloadInstanceRepository, logger, networkAttachmentEvaluator, networkAttachmentEnumeration, providerRegistry, hostBuilds, rollFleet, workloadOrchestratorSettings);
        snapshots = new PluginUpdateSnapshots(
            db, trustedKeysSource, logger, options);
        stager = new PluginWorkloadUpdateStager(
            db, consentStore, auditWriter, clock, workloadUpdateInitiator, workloadInstanceRepository, workloadParameterSecretCodec, logger, attachmentPins, hostBuilds, activeUpdates, workloadRequirements, updateReview, autoUpdatePark, locks);
        installCounts = new PluginInstallCounts(db, logger);
        installer = new PluginReleaseInstaller(
            db, authorizationService, auditWriter, logger, typeActivationGate, capabilities, versionPruner, artifactRetention, options, installGate, downloader, locks,
            new PluginInstallAdmission(
                db, authorizationService, auditWriter, hostPolicy, secretProviderRegistry, workloadInstanceRepository, workloadParameterSecretCodec, hostRuntime, providerSwitchGate, capabilities, secretReferenceOptions, logger, options, signatureRevalidation, downloader, workloadGates),
            new PluginArtifactStaging(
                trustedKeysSource, auditWriter, credentialStore, wasmHotInstaller, partsDescriber, hostRuntime, options, downloader, snapshots),
            new PluginInstanceConfigMerge(
                db, authorizationService, auditWriter, rawSettingsReader, rawSettingsWriter, secretProviderRegistry, clock, configWriteCoordinator, pluginRegistry, secretReferenceOptions),
            new PluginInstallGrantCommit(
                db, consentStore, auditWriter, clock, clusterBus, workloadInstanceRepository, workloadRequirements, logger),
            new PluginInstallWorkloadUpdate(
                db, auditWriter, activeUpdates, logger, workloadGates, stager, installCounts),
            new PluginInstallActivation(
                auditWriter, pluginInstanceManager, wasmHotInstaller, nativePluginTypeRegistrar, workloadInstanceRepository, logger, consentEnforcer, runtimeRecords, safeModeState, workloadLifecycle, workloadGates),
            installCounts);
        autoUpdates = new PluginAutoUpdateProcessor(
            db, auditWriter, clock, logger, hostBuilds, rollFleet, activeUpdates, hostRuntime, options, installer, snapshots, stager);
        synchronizer = new PluginRepositorySynchronizer(
            db, auditWriter, lockProvider, clock, ociClient, credentialStore, logger, rejectedOciTags, replicaPhase, options, time, downloader, autoUpdates);
        repositories = new PluginRepositoryAdministration(
            db, trustedKeysSource, authorizationService, auditWriter, clock, hostPolicy, activeUpdates, indexesConfig, capabilities, signatureRevalidation, synchronizer);
        trustedKeys = new TrustedSigningKeyAdministration(
            db, trustedKeysSource, trustedKeysConfig, authorizationService, auditWriter, clock, logger, trustedKeysRevalidation, signatureRevalidation);
        rePuller = new PluginArtifactRePuller(
            db, trustedKeysSource, lockProvider, credentialStore, logger, artifactStore, options, signatureRevalidation, downloader);
    }

    internal IPluginInstallGate InstallGate { get; }

    internal PluginWorkloadUpdateStager WorkloadUpdates => stager;

    internal PluginInstallLocks InstallLocks => locks;

    public static string ResolveInstallRoot(PluginsOptions options) => PluginInstalledArtifacts.ResolveInstallRoot(options);

    public static IReadOnlyList<string> ResolveLoadRoots(PluginsOptions options) => PluginInstalledArtifacts.ResolveLoadRoots(options);

    public Task<IReadOnlyCollection<PluginRepositoryDto>> ListRepositoriesAsync(Guid actorUserId, CancellationToken cancellationToken = default)
        => repositories.ListRepositoriesAsync(actorUserId, cancellationToken);

    public Task<PluginRepositoryDto> AddRepositoryAsync(Guid actorUserId, AddPluginRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
        => repositories.AddRepositoryAsync(actorUserId, request, caller, cancellationToken);

    public Task DeleteRepositoryAsync(Guid actorUserId, Guid repositoryId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
        => repositories.DeleteRepositoryAsync(actorUserId, repositoryId, caller, cancellationToken);

    public Task SyncRepositoryAsync(Guid actorUserId, Guid repositoryId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
        => repositories.SyncRepositoryAsync(actorUserId, repositoryId, caller, cancellationToken);

    public Task SyncRepositorySystemAsync(Guid repositoryId, CancellationToken cancellationToken = default)
        => repositories.SyncRepositorySystemAsync(repositoryId, cancellationToken);

    public Task<IReadOnlyCollection<PluginRepositoryReleaseDto>> ListReleasesAsync(Guid actorUserId, Guid repositoryId, CancellationToken cancellationToken = default)
        => repositories.ListReleasesAsync(actorUserId, repositoryId, cancellationToken);

    public Task<PluginRepositoryDto> SetSigningKeyAsync(Guid actorUserId, Guid repositoryId, SetPluginRepositorySigningKeyRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
        => repositories.SetSigningKeyAsync(actorUserId, repositoryId, request, caller, cancellationToken);

    public Task<InstallPluginFromRepositoryResponse> InstallAsync(
        Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor,
        CancellationToken cancellationToken = default)
        => installer.InstallAsync(actorUserId, repositoryId, request, caller, cancellationToken);

    public Task IncrementInstallCountAsync(Guid repositoryId, string version, CancellationToken cancellationToken)
        => installCounts.IncrementInstallCountAsync(repositoryId, version, cancellationToken);

    public Task<IReadOnlyCollection<TrustedSigningKeyDto>> ListTrustedSigningKeysAsync(Guid actorUserId, CancellationToken cancellationToken = default)
        => trustedKeys.ListTrustedSigningKeysAsync(actorUserId, cancellationToken);

    public Task<TrustedSigningKeyDto> TrustSigningKeyAsync(Guid actorUserId, TrustSigningKeyRequest request, CancellationToken cancellationToken = default)
        => trustedKeys.TrustSigningKeyAsync(actorUserId, request, cancellationToken);

    public Task<TrustedSigningKeyDto> RevokeTrustedSigningKeyAsync(Guid actorUserId, Guid trustedKeyId, CancellationToken cancellationToken = default)
        => trustedKeys.RevokeTrustedSigningKeyAsync(actorUserId, trustedKeyId, cancellationToken);

    Task<int> IInstalledSignatureRevalidator.RevalidateAsync(TrustedKeysConfig trusted, CancellationToken cancellationToken) =>
        trustedKeys.RevalidateAllInstalledSignaturesAsync(trusted, cancellationToken);

    internal Task<int> RevalidateInstalledSignaturesAsync(
        PluginRepository repo, CancellationToken cancellationToken, TrustedKeysConfig? trustedKeys = null)
        => signatureRevalidation.RevalidateInstalledSignaturesAsync(repo, cancellationToken, trustedKeys);

    public Task SyncWithLockAsync(Guid repositoryId, Guid? actorUserId, CancellationToken cancellationToken, bool waitForLock = false)
        => synchronizer.SyncWithLockAsync(repositoryId, actorUserId, cancellationToken, waitForLock);

    public Task SyncInternalAsync(
        Guid repositoryId, Guid? actorUserId, CancellationToken cancellationToken, CancellationToken syncLockLost = default)
        => synchronizer.SyncInternalAsync(repositoryId, actorUserId, cancellationToken, syncLockLost);

    public Task ProcessAutoUpdateSubscriptionsAsync(
        Guid repositoryId, CancellationToken cancellationToken, CancellationToken syncLockLost = default)
        => autoUpdates.ProcessAutoUpdateSubscriptionsAsync(repositoryId, cancellationToken, syncLockLost);

    internal Task<PluginSnapshot?> BuildCandidateSnapshotForVersionAsync(
        Guid repositoryId, string version, CancellationToken cancellationToken, string? previousVerifyingKey = null)
        => snapshots.BuildCandidateSnapshotForVersionAsync(repositoryId, version, cancellationToken, previousVerifyingKey);

    internal Task<PluginSnapshot?> BuildPreviousSnapshotAsync(
        Guid repositoryId, string pluginTypeId, string candidateVersion, CancellationToken cancellationToken)
        => snapshots.BuildPreviousSnapshotAsync(repositoryId, pluginTypeId, candidateVersion, cancellationToken);

    public int TryDeleteInstalledArtifact(string pluginTypeId)
        => PluginInstalledArtifacts.TryDeleteInstalledArtifact(options, pluginTypeId, logger);

    public int TryDeleteInstalledArtifactsBefore(string pluginTypeId, DateTimeOffset artifactAgeCutoffUtc)
        => PluginInstalledArtifacts.TryDeleteInstalledArtifactsBefore(options, pluginTypeId, artifactAgeCutoffUtc, logger);

    public Task<string> EnsureArtifactPresentAsync(Guid repositoryId, string version, CancellationToken cancellationToken)
        => rePuller.EnsureArtifactPresentAsync(repositoryId, version, cancellationToken);

    public Task<bool> TryPopulateStoredArtifactAsync(Guid repositoryId, string version, CancellationToken cancellationToken)
        => rePuller.TryPopulateStoredArtifactAsync(repositoryId, version, cancellationToken);
}
