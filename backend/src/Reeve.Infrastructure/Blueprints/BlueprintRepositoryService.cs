using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Repositories;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Editor;

namespace Reeve.Infrastructure.Blueprints;

internal sealed class BlueprintRepositoryService : IBlueprintRepositoryService
{
    private readonly IObjectStorageProvider objectStorageProvider;
    private readonly ILogger<BlueprintRepositoryService> logger;
    private readonly BlueprintRepositoryAdministration repositories;
    private readonly BlueprintRepositorySynchronizer synchronizer;
    private readonly BlueprintRepositorySyncUnit syncUnit;
    private readonly BlueprintCatalogQueries catalog;
    private readonly BlueprintInstaller installer;
    private readonly BlueprintInstallationUpdater updater;
    private readonly BlueprintInstallationRecords installations;
    private readonly BlueprintInstallationValidation validation;

    public BlueprintRepositoryService(
        ReeveDbContext db,
        WorkflowDbContext workflowDb,
        IDeviceModelRevalidator modelRevalidator,
        IWorkflowEditorTransaction workflowTransaction,
        WorkflowService workflowService,
        WorkflowDraftPublisher draftPublisher,
        WorkflowCompilationService compiler,
        IWorkflowDefinitionSecrets workflowSecrets,
        IAuditWriter auditWriter,
        ISystemClock clock,
        IHttpClientFactory httpClientFactory,
        BlueprintBindingValidator bindingValidator,
        IOptions<BlueprintsOptions> options,
        IObjectStorageProvider objectStorageProvider,
        IAuthorizationService authorizationService,
        RepositoryHostPolicy hostPolicy,
        IRepositoryCredentialStore credentialStore,
        SsrfGuard ssrfGuard,
        IBlockedEgressRecorder blockedEgressRecorder,
        IServiceScopeFactory scopeFactory,
        IChangeLog changeLog,
        IFeatureConfig<IndexesConfig> indexesConfig,
        IDeploymentCapabilities capabilities,
        WorkflowBlockRegistry blockRegistry,
        IClusterMutexProvider syncLocks,
        IOptions<BlueprintMarketplaceOptions> marketplaceOptions,
        ILogger<BlueprintRepositoryService> logger)
    {
        this.objectStorageProvider = objectStorageProvider;
        this.logger = logger;

        var blobs = new BlueprintCacheBlobs(objectStorageProvider);
        var scriptGate = new BlueprintScriptGate(authorizationService, auditWriter, capabilities, blockRegistry);
        var entryGate = new BlueprintEntryGate(db, blobs, scriptGate, options);
        var bindingCheck = new BlueprintBindingCheck(bindingValidator);
        var workflowRerender = new BlueprintWorkflowRerender(workflowDb, workflowService, compiler, workflowSecrets, clock);
        var history = new BlueprintInstallHistoryWriter(db, clock, objectStorageProvider, marketplaceOptions, logger);

        repositories = new BlueprintRepositoryAdministration(
            db, auditWriter, clock, capabilities, indexesConfig,
            new BlueprintRepositoryUrlAdmission(hostPolicy, ssrfGuard, blockedEgressRecorder));
        synchronizer = new BlueprintRepositorySynchronizer(db, capabilities, auditWriter, syncLocks, scopeFactory);
        syncUnit = new BlueprintRepositorySyncUnit(
            db, blobs,
            new BlueprintRepositoryStaging(httpClientFactory, credentialStore, clock, options, blobs, scopeFactory, hostPolicy, indexesConfig));
        catalog = new BlueprintCatalogQueries(db, blobs, scriptGate);
        installer = new BlueprintInstaller(
            entryGate, bindingCheck, new BlueprintInstallationImport(db, workflowService, clock, changeLog), draftPublisher, auditWriter);
        updater = new BlueprintInstallationUpdater(
            db, entryGate, bindingCheck, workflowRerender,
            new BlueprintInstallationRerender(db, workflowTransaction, modelRevalidator, workflowRerender, history, changeLog, auditWriter),
            history, auditWriter);
        installations = new BlueprintInstallationRecords(db, workflowDb, auditWriter);
        validation = new BlueprintInstallationValidation(db, blobs, bindingCheck, auditWriter, logger);
    }

    public Task<BlueprintRepositoryDto> AddRepositoryAsync(Guid userId, AddBlueprintRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default) =>
        repositories.AddAsync(userId, request, caller, cancellationToken);

    public Task<IReadOnlyCollection<BlueprintRepositoryDto>> GetRepositoriesAsync(CancellationToken cancellationToken = default) =>
        repositories.GetAllAsync(cancellationToken);

    public async Task DeleteRepositoryAsync(Guid userId, Guid repoId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default)
    {
        var snapshotKeys = await repositories.DeleteAsync(userId, repoId, caller, cancellationToken);
        await BlueprintRepositoryRemoval.DeleteSnapshotsAsync(objectStorageProvider, snapshotKeys, logger);
    }

    public Task<BlueprintRepositoryDto> UpdateRepositoryAsync(Guid userId, Guid repoId, UpdateBlueprintRepositoryRequest request, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default) =>
        repositories.UpdateAsync(userId, repoId, request, caller, cancellationToken);

    public Task SyncRepositoryAsync(Guid? userId, Guid repoId, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default) =>
        synchronizer.SyncRepositoryAsync(userId, repoId, caller, cancellationToken);

    internal Task SyncRepositoryStagedAsync(Guid repositoryId, bool fetchWhenRevisionUnknown, CancellationToken cancellationToken) =>
        synchronizer.SyncRepositoryStagedAsync(repositoryId, fetchWhenRevisionUnknown, cancellationToken);

    internal Task<bool> RecordSyncFailureAsync(Guid repositoryId, Exception failure, CancellationToken cancellationToken) =>
        synchronizer.RecordSyncFailureAsync(repositoryId, failure, cancellationToken);

    internal Task SyncRepositoryUnderLockAsync(Guid repositoryId, bool fetchWhenRevisionUnknown, CancellationToken cancellationToken) =>
        syncUnit.SyncUnderLockAsync(repositoryId, fetchWhenRevisionUnknown, cancellationToken);

    internal Task<bool> RecordSyncFailureInUnitAsync(Guid repositoryId, string error, CancellationToken cancellationToken) =>
        syncUnit.RecordSyncFailureAsync(repositoryId, error, cancellationToken);

    public Task<IReadOnlyCollection<BlueprintSummaryDto>> ListBlueprintsAsync(
        string? tag, Guid? repoId, string? trust, string? search,
        Guid? currentUserId, CancellationToken cancellationToken = default) =>
        catalog.ListAsync(tag, repoId, trust, search, currentUserId, cancellationToken);

    public Task<BlueprintDetailsDto> GetBlueprintDetailsAsync(Guid repoId, string blueprintId, Guid? currentUserId, CancellationToken cancellationToken = default) =>
        catalog.GetDetailsAsync(repoId, blueprintId, currentUserId, cancellationToken);

    public Task<InstallBlueprintResponse> InstallBlueprintAsync(
        Guid userId, Guid homeId, Guid repoId, string blueprintId,
        InstallBlueprintWithInputsRequest request, bool approveScripts,
        CancellationToken cancellationToken = default) =>
        installer.InstallAsync(userId, homeId, repoId, blueprintId, request, approveScripts, cancellationToken);

    public Task<BlueprintInstallationDto> GetInstallationAsync(
        Guid userId, Guid installationId, CancellationToken cancellationToken = default) =>
        installations.GetAsync(userId, installationId, cancellationToken);

    public Task<IReadOnlyCollection<BlueprintInstallationDto>> GetInstallationsAsync(
        Guid userId, CancellationToken cancellationToken = default) =>
        installations.GetAllAsync(userId, cancellationToken);

    public Task<UpdateBlueprintResult> UpdateInstallationAsync(
        Guid userId, Guid homeId, Guid installationId, bool approveScripts = false, bool discardDraft = false,
        CancellationToken cancellationToken = default) =>
        updater.UpdateAsync(userId, homeId, installationId, approveScripts, discardDraft, cancellationToken);

    public Task<IReadOnlyCollection<BindingValidationError>> GetBindingErrorsAsync(
        Guid userId, Guid homeId, Guid installationId, CancellationToken cancellationToken = default) =>
        validation.GetBindingErrorsAsync(userId, homeId, installationId, cancellationToken);

    public Task<BlueprintInstallationDto> RepairInstallationAsync(
        Guid userId, Guid homeId, Guid installationId,
        RepairInstallationRequest request, bool approveScripts = false, bool discardDraft = false,
        CancellationToken cancellationToken = default) =>
        updater.RepairAsync(userId, homeId, installationId, request, approveScripts, discardDraft, cancellationToken);

    public Task ValidateAllInstallationsAsync(
        Guid userId, Guid homeId, CancellationToken cancellationToken = default) =>
        validation.ValidateAllAsync(userId, homeId, cancellationToken);

    public Task<IReadOnlyCollection<UpdateAvailableDto>> CheckForUpdatesAsync(Guid userId, CancellationToken cancellationToken = default) =>
        installations.CheckForUpdatesAsync(userId, cancellationToken);

    public Task UninstallBlueprintAsync(Guid userId, Guid installationId, CancellationToken cancellationToken = default) =>
        installations.UninstallAsync(userId, installationId, cancellationToken);
}
