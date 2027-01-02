using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginRepositoryService : IPluginRepositoryService
{
    internal const string RepositoryReleaseEntityType = "PluginRepositoryRelease";

    internal const string InstallFailedAction = "plugin.install.failed";

    internal const string PluginInstanceEntityType = "PluginInstance";

    internal const string PluginRepositoryEntityType = "PluginRepository";

    internal const string RepositoryNotFoundCode = "repository_not_found";

    internal const string RepositoryNotOnHostCode = "repository_not_on_host";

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

    private readonly Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime;
    private readonly PluginUpdateSnapshots snapshots;
    private readonly PluginWorkloadUpdateStager stager;
    private readonly PluginReleaseInstaller installer;
    private readonly PluginInstallCounts installCounts;
    private readonly PluginAutoUpdateProcessor autoUpdates;
    private readonly PluginRepositorySynchronizer synchronizer;
    private readonly PluginRepositoryAdministration repositories;
    private readonly TrustedSigningKeyAdministration trustedKeys;

    public PluginRepositoryService(
        ReeveDbContext db,
        Reeve.Infrastructure.BusinessEvents.IBusinessEvents businessEvents,
        ITrustedKeysSource trustedKeysSource,
        IFeatureConfig<TrustedKeysConfig> trustedKeysConfig,
        Reeve.Infrastructure.Workloads.Consent.IDeploymentConsentStore consentStore,
        IAuthorizationService authorizationService,
        IAuditWriter auditWriter,
        IPluginInstanceManager pluginInstanceManager,
        Reeve.Infrastructure.Integrations.IInstanceConfigReader rawSettingsReader,
        Reeve.Infrastructure.Integrations.IInstanceConfigWriter rawSettingsWriter,
        Reeve.Application.Secrets.ISecretProviderRegistry secretProviderRegistry,
        IOptions<PluginsOptions> pluginsOptions,
        ISystemClock clock,
        GitHubPluginProvider gitHubProvider,
        Providers.GitLabPluginProvider gitLabProvider,
        Reeve.Application.Repositories.IOciArtifactClient ociClient,
        Reeve.Application.Repositories.IRepositoryCredentialStore credentialStore,
        Reeve.Infrastructure.Repositories.RepositoryHostPolicy hostPolicy,
        IPluginTypeView pluginTypes,
        PluginRegistry pluginRegistry,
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
        IActivePluginUpdates activeUpdates,
        Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer? consentEnforcer,
        Reeve.Workloads.Abstractions.IWorkloadRequirementsService? workloadRequirements,
        Reeve.Infrastructure.Workloads.Update.IWorkloadUpdateReviewService? updateReview,
        Reeve.Infrastructure.Workloads.Update.IWorkloadAutoUpdateParkStore? autoUpdatePark,
        Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator configWriteCoordinator,
        RejectedOciTagMemo rejectedOciTags,
        Operations.IPluginOperations operations,
        PluginPoolCheck poolCheck,
        Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime,
        Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs repositorySyncs,
        IFeatureConfig<IndexesConfig> indexesConfig,
        Reeve.Application.Workloads.IWorkloadProviderSwitchGate providerSwitchGate,
        IDeploymentCapabilities capabilities,
        Reeve.Infrastructure.Workloads.Consent.IWorkloadWriteTransaction workloadWrites,
        Reeve.Workloads.Abstractions.IWorkloadReconcileNudge reconcileNudge,
        Reeve.Workloads.Abstractions.IWorkloadLifecycleService? workloadLifecycle = null,
        Reeve.Workloads.Abstractions.IWorkloadOrchestratorSettingsService? workloadOrchestratorSettings = null,
        IOptionsMonitor<SecretReferenceOptions>? secretReferenceOptions = null,
        IPluginArtifactRetention? artifactRetention = null,
        TimeProvider? timeProvider = null,
        IInstalledSignatureRevalidator? signatureRevalidation = null)
    {
        this.hostRuntime = hostRuntime;
        var options = pluginsOptions.Value;
        var time = timeProvider ?? TimeProvider.System;
        var downloader = new PluginArtifactDownloader(
            gitHubProvider, gitLabProvider, ociClient, artifactStore, options);
        var workloadGates = new PluginInstallWorkloadGates(
            db, consentStore, auditWriter, workloadInstanceRepository, logger, networkAttachmentEvaluator, networkAttachmentEnumeration, providerRegistry, workloadOrchestratorSettings);
        snapshots = new PluginUpdateSnapshots(db, trustedKeysSource, logger);
        stager = new PluginWorkloadUpdateStager(
            db, auditWriter, workloadUpdateInitiator, workloadInstanceRepository, workloadParameterSecretCodec, logger, attachmentPins, activeUpdates, workloadRequirements, updateReview, autoUpdatePark);
        installCounts = new PluginInstallCounts(db, logger);
        var configMerge = new PluginInstanceConfigMerge(
            db, authorizationService, auditWriter, rawSettingsReader, rawSettingsWriter, secretProviderRegistry, clock, configWriteCoordinator, pluginRegistry, secretReferenceOptions);
        var grantCommit = new PluginInstallGrantCommit(
            db, consentStore, auditWriter, businessEvents, clock, clusterBus, workloadInstanceRepository, workloadRequirements, logger);
        installer = new PluginReleaseInstaller(
            db, authorizationService, auditWriter, logger, capabilities, artifactRetention, operations, poolCheck, time, downloader,
            new PluginInstallAdmission(
                db, authorizationService, auditWriter, hostPolicy, secretProviderRegistry, workloadInstanceRepository, workloadParameterSecretCodec, hostRuntime, providerSwitchGate, capabilities, secretReferenceOptions, logger, downloader, workloadGates),
            new PluginArtifactStaging(
                trustedKeysSource, auditWriter, credentialStore, partsDescriber, hostRuntime, options, downloader, snapshots),
            configMerge,
            grantCommit,
            new PluginInstallWorkloadUpdate(
                db, auditWriter, logger, workloadGates, stager, installCounts, grantCommit, configMerge),
            new PluginInstallActivation(
                auditWriter, pluginInstanceManager, pluginTypes, pluginRegistry, workloadInstanceRepository, logger, consentEnforcer, workloadLifecycle, workloadGates, workloadWrites, reconcileNudge),
            installCounts, activeUpdates, new PluginConsentRefresh(consentEnforcer, clusterBus, logger));
        autoUpdates = new PluginAutoUpdateProcessor(
            db, auditWriter, clock, logger, activeUpdates, hostRuntime, options, installer, snapshots, stager, workloadInstanceRepository);
        synchronizer = new PluginRepositorySynchronizer(
            db, auditWriter, clock, ociClient, credentialStore, logger, rejectedOciTags, options, downloader, autoUpdates);
        repositories = new PluginRepositoryAdministration(
            db, trustedKeysSource, authorizationService, auditWriter, clock, hostPolicy, activeUpdates, indexesConfig, capabilities, signatureRevalidation, repositorySyncs, workloadInstanceRepository, logger);
        trustedKeys = new TrustedSigningKeyAdministration(
            db, trustedKeysSource, trustedKeysConfig, authorizationService, auditWriter, clock);
    }

    internal PluginWorkloadUpdateStager WorkloadUpdates => stager;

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
        => repositories.ListReleasesAsync(actorUserId, repositoryId, hostRuntime, cancellationToken);

    public Task<PluginRepositoryDto> SetSigningKeyAsync(Guid actorUserId, Guid repositoryId, SetPluginRepositorySigningKeyRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
        => repositories.SetSigningKeyAsync(actorUserId, repositoryId, request, caller, cancellationToken);

    public Task<InstallPluginFromRepositoryResponse> InstallApprovedUpdateAsync(
        Guid actorUserId, Guid repositoryId, InstallPluginFromRepositoryRequest request, PluginGrantReading reviewed, CapabilityCaller caller = CapabilityCaller.Actor,
        CancellationToken cancellationToken = default)
        => installer.InstallApprovedUpdateAsync(actorUserId, repositoryId, request, reviewed, caller, cancellationToken);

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

    internal Task SyncInternalAsync(Guid repositoryId, Guid? actorUserId, CancellationToken cancellationToken)
        => synchronizer.SyncAsync(repositoryId, actorUserId, cancellationToken);

    public Task ProcessAutoUpdateSubscriptionsAsync(Guid repositoryId, CancellationToken cancellationToken)
        => autoUpdates.ProcessAutoUpdateSubscriptionsAsync(repositoryId, cancellationToken);

    internal Task<PluginSnapshot?> BuildCandidateSnapshotForVersionAsync(
        Guid repositoryId, string version, CancellationToken cancellationToken, string? previousVerifyingKey = null)
        => snapshots.BuildCandidateSnapshotForVersionAsync(repositoryId, version, cancellationToken, previousVerifyingKey);

    internal Task<PluginSnapshot?> BuildPreviousSnapshotAsync(string pluginTypeId, CancellationToken cancellationToken)
        => snapshots.BuildPreviousSnapshotAsync(pluginTypeId, cancellationToken);
}
