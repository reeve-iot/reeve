using System.Diagnostics;
using System.Text.Json;
using Reeve.PluginPackaging.Hosts;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Common;
using Reeve.Application.Configuration;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Secrets;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Application.Secrets;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class PluginManagementService(
    ReeveDbContext dbContext,
    IDeviceModelGate modelGate,
    IDeviceModelJobSignal modelJobSignal,
    PluginRegistry pluginRegistry,
    Reeve.Application.Secrets.ISecretProviderRegistry secretProviderRegistry,
    IPluginInstanceManager pluginInstanceManager,
    IPluginAssemblyChangeStore assemblyChangeStore,
    IAuditWriter auditWriter,
    IntegrationSettingsStore settingsStore,
    IAuthorizationService authorizationService,
    ISystemClock systemClock,
    Microsoft.Extensions.Options.IOptionsMonitor<PluginsOptions> pluginsOptions,
    Reeve.Infrastructure.Workloads.Consent.IDeploymentConsentStore consentStore,
    Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadInstanceRepository,
    Reeve.Workloads.EntityFrameworkCore.Persistence.WorkloadsDbContext workloadsDbContext,
    IActivePluginUpdates activeUpdates,
    Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer? consentEnforcer,
    Reeve.Infrastructure.Cluster.IReplicaIdentity replicaIdentity,
    IDeviceHistorySweepSignal historySweep,
    Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts deviceAlerts,
    Reeve.Workloads.Core.WorkloadParameterSecretCodec workloadParameterSecretCodec,
    Reeve.Cluster.IChangeLog changeLog,
    PluginTypeActivationGate activationGate,
    IPluginArtifactStore artifactStore,
    Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider distributedLockProvider,
    IPluginHealthView pluginHealthView,
    Reeve.Application.Workloads.IWorkloadProviderSwitchGate providerSwitchGate,
    Runtime.PluginRuntimeRecords runtimeRecords,
    IDeploymentCapabilities capabilities,
    Reeve.Infrastructure.Plugins.Flows.IPluginFlows flows,
    Reeve.Infrastructure.Plugins.Pools.IPoolHostRefusals poolHostRefusals,
    IPluginInstalledArtifactDeleter? artifactDeleter = null,
    ILogger<PluginManagementService>? logger = null,
    Reeve.Workloads.Abstractions.IWorkloadLifecycleService? workloadLifecycle = null,
    Reeve.Workloads.Abstractions.IWorkloadDeploymentContextSource? workloadDeploymentContextSource = null,
    IInstalledPluginTypeResolver? typeResolver = null,
    Microsoft.Extensions.Options.IOptionsMonitor<SecretReferenceOptions>? secretReferenceOptions = null,
    IConfigView<PluginTypeState>? pluginTypeStateView = null,
    Repairs.IAlertSubscriberWithdrawal? alertSubscribers = null,
    NativeBlockRetirements? blockRetirements = null,
    PluginInstanceCacheJanitor? cacheJanitor = null,
    IPluginInstanceLifecycleWriter? lifecycleWriter = null,
    Pools.Pooled.IPooledTypeRelease? pooledTypeRelease = null)
    : IPluginManagementService
{
    private const string PluginInstanceEntityType = "PluginInstance";

    private readonly ILogger<PluginManagementService> logger = logger ?? NullLogger<PluginManagementService>.Instance;

    private readonly IPluginInstanceLifecycleWriter lifecycleWriter = lifecycleWriter ?? new PluginInstanceLifecycleWriter(dbContext, changeLog);

    private static readonly TimeSpan ArtifactRetentionGracePeriod = TimeSpan.FromMinutes(5);

    private const string ArtifactRetainedAuditAction = "plugin.type.artifact_retained";

    private const string ArtifactDeleteFailedReason = "artifact_delete_failed";
    private const string ReclaimDeadlinePassedReason = "reclaim_deadline_passed";

    private const string InstallLockHeldReason = "install_lock_held";

    private bool RequiresReferences => secretReferenceOptions?.CurrentValue.RequireReferences == true
        && secretProviderRegistry.Providers.Count > 0;

    public async Task<IReadOnlyCollection<PluginTypeResponse>> GetPluginTypesAsync(Guid actorUserId, CancellationToken ct)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, ct);

        var pluginTypeState = pluginTypeStateView?.TryGet();
        var factories = PluginTypeState.OfferedFactories(pluginRegistry, pluginTypeState).ToArray();

        var instanceSummaries = await dbContext.PluginInstances
            .GroupBy(pi => pi.PluginTypeId)
            .Select(g => new
            {
                PluginTypeId = g.Key,
                Count = g.Count(),
            })
            .ToDictionaryAsync(g => g.PluginTypeId, ct);

        var trustedKeys = BadgeKeys(pluginsOptions.CurrentValue.VerifiedPublicKeys);

        var installations = await dbContext.PluginInstallations.AsNoTracking().ToListAsync(ct);

        var grants = await dbContext.PluginGrants.AsNoTracking().ToListAsync(ct);

        var responses = new List<PluginTypeResponse>();
        foreach (var factory in factories)
        {
            var supportsConfigFlow = factory is PooledPluginFactory pooled
                ? pooled.SupportsConfigFlow
                : PluginCapabilities.Of<IConfigFlowFactory>(factory)?.StartStep is not null;
            instanceSummaries.TryGetValue(factory.PluginTypeId, out var summary);
            var verified = IsVerified(installations, factory.PluginTypeId, trustedKeys);

            var (grantRepositoryId, requested) = await PluginRequestedPermissionsResolver.ResolveAsync(
                dbContext, factory.PluginTypeId, PluginRequestedPermissionsResolver.FromFactory(factory), ct);
            var requiredCodes = new HashSet<string>(requested.RequiredCodes, StringComparer.Ordinal);

            responses.Add(new PluginTypeResponse(
                factory.PluginTypeId,
                factory.DisplayName,
                factory.Description,
                factory.Category.ToString(),
                summary?.Count ?? 0,
                true,
                null,
                factory.ConfigurationSchema.Select(f => f.ToResponse()).ToArray(),
                supportsConfigFlow,
                verified,
                RequestedPermissions: requested.Codes
                    .Select(c => new RequestedPermissionDto(c, requiredCodes.Contains(c))).ToArray(),
                RequestedDeviceTypes: requested.DeviceTypeNames.ToArray(),
                RequestedHosts: requested.Hosts.ToArray(),
                RequiresConsent: RequiresConsent(grants, grantRepositoryId, factory.PluginTypeId),
                PoolId: (factory as PooledPluginFactory)?.AssignedPool,
                RunsInPool: factory is PooledPluginFactory));
        }
        return responses;
    }

    private async Task<PluginInstance> RequireManageableInstanceAsync(Guid instanceId, CancellationToken ct)
    {
        var instance = await dbContext.PluginInstances.FirstOrDefaultAsync(pi => pi.Id == instanceId, ct);
        if (instance is null || PlatformOwnedPluginInstance.IsPlatformOwned(instance))
        {
            throw new PluginInstanceNotFoundException(instanceId);
        }
        return instance;
    }

    private static void RefuseWhileDeleting(PluginInstance instance)
    {
        if (instance.IsDeleting)
            throw new PluginInstanceDeletingException(instance.Id);
    }

    private async Task EnsureManageableInstanceExistsAsync(Guid instanceId, CancellationToken ct)
    {
        var exists = await dbContext.PluginInstances.OperatorVisible()
            .AnyAsync(pi => pi.Id == instanceId, ct);
        if (!exists)
        {
            throw new PluginInstanceNotFoundException(instanceId);
        }
    }

    internal static bool RequiresConsent(
        IEnumerable<PluginGrant> grants, Guid grantRepositoryId, string pluginTypeId)
        => Reeve.Domain.Entities.DeploymentGrantPrecedence.ForSource(
            grants, grantRepositoryId, pluginTypeId) is null;

    internal static bool IsVerified(
        IEnumerable<PluginInstallation> installations, string pluginTypeId, IReadOnlySet<string> trustedKeys)
    {
        var installation = PluginInstallationPrecedence.Pick(installations, pluginTypeId);
        return installation is not null
            && installation.SignatureStatus == SignatureStatus.Verified
            && installation.VerifyingPublicKeyMlDsa65 is { } key
            && trustedKeys.Contains(key.Trim());
    }

    internal static IReadOnlySet<string> BadgeKeys(IEnumerable<string>? configured) =>
        NormalizeTrustedKeys((configured ?? []).Append(Reeve.Infrastructure.Persistence.SeedData.SeedIds.OfficialPublisherPublicKeyMlDsa65));

    private static HashSet<string> NormalizeTrustedKeys(IEnumerable<string>? keys)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (keys is null) return set;
        foreach (var raw in keys)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            set.Add(raw.Trim());
        }
        return set;
    }

    public async Task<IReadOnlyCollection<PluginInstanceResponse>> GetInstancesAsync(Guid actorUserId, CancellationToken ct)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, ct);

        var instances = await dbContext.PluginInstances
            .OperatorVisible()
            .OrderBy(pi => pi.DisplayName)
            .ToListAsync(ct);

        var statuses = await dbContext.IntegrationStatuses
            .Where(s => s.PluginInstanceId != null)
            .ToDictionaryAsync(s => s.PluginInstanceId!.Value, ct);

        var installationByType = (await dbContext.PluginInstallations.AsNoTracking().ToListAsync(ct))
            .GroupBy(i => i.PluginTypeId, StringComparer.OrdinalIgnoreCase)
            .Select(group => PluginInstallationPrecedence.Pick(group, group.Key))
            .OfType<PluginInstallation>()
            .ToDictionary(i => i.PluginTypeId, i => i, StringComparer.OrdinalIgnoreCase);

        var result = new List<PluginInstanceResponse>(instances.Count);
        var healthById = await pluginHealthView.ReadAsync(instances, ct);
        foreach (var instance in instances)
        {
            var maskedConfig = await GetMaskedInstanceConfigAsync(instance.Id, instance.PluginTypeId, instance.SensitiveFieldNamesJson, ct);
            var health = healthById[instance.Id];
            statuses.TryGetValue(instance.Id, out var status);
            installationByType.TryGetValue(instance.PluginTypeId, out var installation);
            result.Add(MapInstanceResponse(instance, maskedConfig, health, status, installation: installation));
        }

        return result;
    }

    public async Task<IReadOnlyCollection<PluginNavEntryResponse>> GetNavigationEntriesAsync(Guid actorUserId, CancellationToken ct)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, ct);

        var enabledInstances = await dbContext.PluginInstances
            .OperatorVisible()
            .Where(pi => pi.IsEnabled)
            .OrderBy(pi => pi.DisplayName)
            .ToListAsync(ct);

        var entries = new List<PluginNavEntryResponse>();
        foreach (var instance in enabledInstances)
        {
            AddNavigationEntries(instance, entries);
        }

        return entries;
    }

    private void AddNavigationEntries(PluginInstance instance, List<PluginNavEntryResponse> entries)
    {
        var plugin = pluginInstanceManager.GetLoadedOrRemotePlugin(instance.Id);
        if (PluginCapabilities.Of<Reeve.PluginAbstractions.Navigation.IPluginNavigationProvider>(plugin) is not { } navProvider)
        {
            return;
        }

        List<Reeve.PluginAbstractions.Navigation.PluginNavEntryDescriptor> declared;
        try
        {
            declared = navProvider.NavigationEntries?.ToList() ?? new();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Plugin instance {InstanceId} NavigationEntries getter threw {ExceptionType}; skipping its navigation.",
                instance.Id, ex.GetType().Name);
            return;
        }

        IReadOnlyCollection<string>? declaredViewIds = null;
        if (PluginCapabilities.Of<Reeve.PluginAbstractions.Views.IPluginViewProvider>(plugin) is { } viewProvider)
        {
            try
            {
                declaredViewIds = viewProvider.Views?.Select(v => v.ViewId).ToHashSet(StringComparer.Ordinal)
                    ?? (IReadOnlyCollection<string>)Array.Empty<string>();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Plugin instance {InstanceId} Views getter threw {ExceptionType} while validating navigation targets; skipping its navigation.",
                    instance.Id, ex.GetType().Name);
                return;
            }
        }

        foreach (var entry in declared)
        {
            if (declaredViewIds is null)
            {
                logger.LogWarning("Plugin instance {InstanceId} navigation entry targets view {ViewId} but the plugin exposes no views; dropping the entry.",
                    instance.Id, entry.ViewId);
                continue;
            }
            if (!declaredViewIds.Contains(entry.ViewId))
            {
                logger.LogWarning("Plugin instance {InstanceId} navigation entry targets undeclared view {ViewId}; dropping the entry.",
                    instance.Id, entry.ViewId);
                continue;
            }

            entries.Add(new PluginNavEntryResponse(
                InstanceId: instance.Id,
                PluginTypeId: instance.PluginTypeId,
                Label: entry.Label,
                ViewId: entry.ViewId,
                Icon: entry.Icon));
        }
    }

    public async Task<PluginInstanceResponse> GetInstanceAsync(Guid actorUserId, Guid instanceId, CancellationToken ct)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, ct);

        var instance = await RequireManageableInstanceAsync(instanceId, ct);

        var maskedConfig = await GetMaskedInstanceConfigAsync(instanceId, instance.PluginTypeId, instance.SensitiveFieldNamesJson, ct);
        var health = await ReadHealthAsync(instance, ct);
        var status = await dbContext.IntegrationStatuses.FirstOrDefaultAsync(s => s.PluginInstanceId == instanceId, ct);

        var manifestJson = await ResolveDeploymentManifestJsonAsync(instanceId, ct);

        return MapInstanceResponse(
            instance, maskedConfig, health, status, manifestJson,
            await FindInstallationAsync(instance.PluginTypeId, ct)) with
        {
            ConfigHosts = await ResolveConfigHostsAsync(instance, ct),
        };
    }

    private async Task<IReadOnlyCollection<PluginInstanceConfigHostDto>> ResolveConfigHostsAsync(
        PluginInstance instance, CancellationToken ct)
    {
        var factory = pluginRegistry.Find(instance.PluginTypeId);
        var (repositoryId, requested) = await PluginRequestedPermissionsResolver.ResolveAsync(
            dbContext, instance.PluginTypeId,
            factory is null ? PluginManifestPermissions.Empty : PluginRequestedPermissionsResolver.FromFactory(factory), ct);
        if (!PluginConfigHostToken.AnyIn(requested.Hosts))
            return [];

        var grant = DeploymentGrantPrecedence.ForSource(
            await dbContext.PluginGrants.AsNoTracking().Where(g => g.RepositoryId == repositoryId).ToListAsync(ct),
            repositoryId, instance.PluginTypeId);
        var effective = PluginEffectiveGrant.Resolve(repositoryId, requested,
            grant is null ? null : (grant.GrantedCodes(), grant.GrantedDeviceTypes(), grant.GrantedHosts()));
        var stored = (await settingsStore.ReadInstanceConfigAsync(instance.Id, ct)).Config
            .Where(pair => !SecretReferenceParser.IsReference(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        return PluginConfigHosts.Resolve(effective.Hosts.Tokens, stored).Hosts
            .Select(host => new PluginInstanceConfigHostDto(host.Field, host.Host, host.Port))
            .ToArray();
    }

    private async Task<IReadOnlyList<string>> RequestedHostTokensAsync(string pluginTypeId, IPluginFactory? factory, CancellationToken ct)
    {
        var (_, requested) = await PluginRequestedPermissionsResolver.ResolveAsync(
            dbContext, pluginTypeId,
            factory is null ? PluginManifestPermissions.Empty : PluginRequestedPermissionsResolver.FromFactory(factory), ct);
        return requested.Hosts;
    }

    private async Task<string?> ResolveDeploymentManifestJsonAsync(Guid instanceId, CancellationToken ct)
    {
        if (await ResolveDeploymentManifestAsync(instanceId, ct) is not { } deployment)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Serialize(new { deployment });
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "Serializing the deployment manifest for instance {InstanceId} threw {ExceptionType}; omitting manifestJson.",
                instanceId, ex.GetType().Name);
            return null;
        }
    }

    private async Task<Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest?> ResolveDeploymentManifestAsync(
        Guid instanceId, CancellationToken ct)
    {
        if (workloadDeploymentContextSource is null)
        {
            return null;
        }

        try
        {
            var moduleId = await dbContext.PluginInstances.AsNoTracking()
                .Where(instance => instance.Id == instanceId)
                .Select(instance => instance.PluginTypeId)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(moduleId))
            {
                return null;
            }

            var context = await workloadDeploymentContextSource
                .GetForGroupAsync(moduleId, ct)
                .ConfigureAwait(false);
            return context?.Deployment;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "Resolving the deployment manifest for instance {InstanceId} threw {ExceptionType}; treating it as no deployment.",
                instanceId, ex.GetType().Name);
            return null;
        }
    }

    public async Task<PluginInstanceResponse> CreateInstanceAsync(
        Guid actorUserId,
        CreatePluginInstanceRequest request,
        CancellationToken ct,
        IReadOnlyCollection<string>? additionalSensitiveFieldNames = null,
        CapabilityCaller caller = CapabilityCaller.Actor)
    {
        capabilities.Ensure(CapabilitySwitches.PluginInstall, caller, "Creating a plugin instance is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, ct);
        if (!PluginTypeIdForm.IsCanonical(request.PluginTypeId))
        {
            throw new PluginTypeNotFoundException(request.PluginTypeId ?? string.Empty);
        }

        if (Reeve.Infrastructure.Applications.ApplicationTypeCatalog.IsApplicationTypeId(request.PluginTypeId))
        {
            throw new Reeve.Infrastructure.Applications.ApplicationRefusedException(
                Reeve.Infrastructure.Applications.ApplicationRefusedException.Invalid,
                $"Plugin type '{request.PluginTypeId}' has the id of a Reeve application type, so it cannot have an instance. "
                + "Deploy the application from the Applications page, or install the plugin under another id.");
        }

        var factory = typeResolver is not null
            ? await typeResolver.ResolveAsync(request.PluginTypeId, ct)
            : pluginRegistry.Find(request.PluginTypeId) ?? throw new PluginTypeNotFoundException(request.PluginTypeId);

        var (createDeployment, deploymentResolved) = await ResolveCreateDeploymentAsync(factory.PluginTypeId, ct);
        IReadOnlyDictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters> createCandidates =
            new Dictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters>(StringComparer.Ordinal);
        if (createDeployment is not null)
            await providerSwitchGate.EnsureNoneAsync(ct);
        if (!deploymentResolved && request.DeploymentParameters is { Count: > 0 })
            throw new InvalidOperationException("The workload deployment candidate is unavailable; parameter writes are refused.");
        if (createDeployment is not null)
        {
            createCandidates = await BuildCreateCandidatesAsync(actorUserId, request, createDeployment, ct);
        }

        await using var updateStart = await AcquireInstanceCreateLockAsync(factory.PluginTypeId, ct).ConfigureAwait(false);
        await RefuseInstanceDuringOpenCohortAsync(factory.PluginTypeId, ct).ConfigureAwait(false);
        await RefuseParametersBeyondConsentAsync(factory.PluginTypeId, request.DeploymentParameters, createDeployment, ct).ConfigureAwait(false);

        var (grantRepositoryId, requested) = await PluginRequestedPermissionsResolver.ResolveAsync(
            dbContext, request.PluginTypeId, PluginRequestedPermissionsResolver.FromFactory(factory), ct);
        var config = PluginConfigRequiredFields.WithDeclaredDefaults(factory.ConfigurationSchema, request.Config, blankIsMissing: false,
            PluginConfigHostFields.ReadBy(requested.Hosts));

        EnforceRequiredFields(factory.ConfigurationSchema, config);
        EnforceFieldTypes(factory.ConfigurationSchema, config);
        EnforceTextFieldValueConstraints(factory.ConfigurationSchema, config);
        PluginConfigHosts.RefuseInvalidOwnerValues(requested.Hosts, config);

        var grantToAdd = await BuildGrantToAddAsync(request, grantRepositoryId, requested, ct);

        var now = systemClock.UtcNow;
        var instance = new PluginInstance(Guid.NewGuid(), factory.PluginTypeId, request.DisplayName, request.IsEnabled, now);

        var normalisedOverride = NormaliseOverride(additionalSensitiveFieldNames);
        var serialisedJson = SerializeSensitiveFieldNames(normalisedOverride);
        if (serialisedJson is not null)
        {
            instance.SetSensitiveFieldNamesJson(serialisedJson, now);
        }

        var integrationStatus = new IntegrationStatus(Guid.NewGuid(), instance.Id, IntegrationHealthStatus.Unknown, null, null);

        await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
        try
        {
            dbContext.PluginInstances.Add(instance);
            dbContext.IntegrationStatuses.Add(integrationStatus);
            if (grantToAdd is not null)
            {
                dbContext.PluginGrants.Add(grantToAdd);
            }

            await dbContext.SaveChangesAsync(ct);

        var sensitiveFields = SecretBearingFields.Of(factory.ConfigurationSchema,
            PluginSensitiveFields.Union(null, serialisedJson)).Names;
        await ValidateSecretBindingsAsync(actorUserId, config, new Dictionary<string, string>(), factory.ConfigurationSchema, sensitiveFields, config, ct);
            await settingsStore.SaveInstanceConfigAsync(instance.Id, config, sensitiveFields, now, ct);

            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }

        await AuditSecretBindingChangesAsync(actorUserId, instance.Id, new Dictionary<string, string>(), config, CancellationToken.None);

        IReadOnlySet<string> appliedWorkloads = new HashSet<string>(StringComparer.Ordinal);
        if (workloadLifecycle is not null)
            appliedWorkloads = await MaterializeAndApplyDeploymentParametersAsync(
                workloadLifecycle, instance.Id, request.DeploymentParameters, createDeployment, createCandidates);

        if (createDeployment is not null && appliedWorkloads.Count > 0)
        {
            var changes = WorkloadSecretBindingPolicy.Changes(createDeployment.Workloads, createCandidates, appliedWorkloads);
            await AuditWorkloadBindingChangesAsync(actorUserId, instance.Id, changes, CancellationToken.None);
        }

        if (instance.IsEnabled)
            await pluginInstanceManager.WhenStartedAsync(instance.Id, instance.PluginTypeId, ct);
        var maskedConfig = await GetMaskedInstanceConfigAsync(instance.Id, instance.PluginTypeId, instance.SensitiveFieldNamesJson, ct);
        var health = await ReadHealthAsync(instance, ct);

        return MapInstanceResponse(
            instance, maskedConfig, health, integrationStatus,
            installation: await FindInstallationAsync(instance.PluginTypeId, ct));
    }

    private async Task<(Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? Deployment, bool Resolved)> ResolveCreateDeploymentAsync(
        string pluginTypeId, CancellationToken ct)
    {
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? createDeployment = null;
        var deploymentResolved = workloadDeploymentContextSource is not null;
        if (workloadDeploymentContextSource is not null)
        {
            try
            {
                var context = await workloadDeploymentContextSource.GetForGroupAsync(pluginTypeId, ct).ConfigureAwait(false);
                createDeployment = context?.Deployment;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                deploymentResolved = false;
                logger.LogWarning(
                    "Resolving the deployment manifest for plugin type {PluginTypeId} threw {ExceptionType}; treating it as unavailable for secret parameter validation.",
                    pluginTypeId, ex.GetType().Name);
            }
        }

        return (createDeployment, deploymentResolved);
    }

    private async Task<IReadOnlyDictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters>> BuildCreateCandidatesAsync(
        Guid actorUserId,
        CreatePluginInstanceRequest request,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest createDeployment,
        CancellationToken ct)
    {
        var submittedParameters = request.DeploymentParameters ?? new Dictionary<string, string?>();
        var createCandidates = WorkloadSecretBindingPolicy.BuildCandidates(createDeployment.Workloads,
            new Dictionary<string, IReadOnlyDictionary<string, string?>>(), submittedParameters,
            workloadParameterSecretCodec);
        var changes = WorkloadSecretBindingPolicy.Changes(createDeployment.Workloads, createCandidates);
        if (changes.Count > 0)
            await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.SecretsBind, ct);
        foreach (var workload in createDeployment.Workloads)
            WorkloadSecretBindingPolicy.ValidateReferences([workload], createCandidates[workload.Id].Candidate,
                secretProviderRegistry, workloadParameterSecretCodec);
        if (RequiresReferences && secretProviderRegistry.Providers.Count > 0)
            foreach (var workload in createDeployment.Workloads)
                RequireSecretReferencesPolicy.ValidateWorkloadParameters([workload], createCandidates[workload.Id].Candidate,
                    createCandidates[workload.Id].Prior, true, secretProviderRegistry);
        return createCandidates;
    }

    private async Task<PluginGrant?> BuildGrantToAddAsync(
        CreatePluginInstanceRequest request, Guid grantRepositoryId, PluginManifestPermissions requested, CancellationToken ct)
    {
        PluginGrant? grantToAdd = null;
        if (request.Grant is { } selection)
        {
            var typeAlreadyGranted = Reeve.Domain.Entities.DeploymentGrantPrecedence.ForSource(
                await dbContext.PluginGrants.AsNoTracking()
                    .Where(g => g.RepositoryId == grantRepositoryId).ToListAsync(ct),
                grantRepositoryId, request.PluginTypeId) is not null;
            if (!typeAlreadyGranted)
            {
                var validated = PluginGrantValidation.Validate(
                    requested, selection.GrantedCodes, selection.GrantedDeviceTypes,
                    selection.GrantedHosts);
                grantToAdd = new PluginGrant(
                    grantRepositoryId, request.PluginTypeId,
                    validated.Codes, validated.DeviceTypes, validated.Hosts,
                    systemClock.UtcNow);
            }
        }

        return grantToAdd;
    }

    private async Task AuditWorkloadBindingChangesAsync(Guid actorUserId, Guid instanceId,
        IReadOnlyList<WorkloadSecretBindingPolicy.WorkloadChange> changes, CancellationToken cancellationToken)
    {
        foreach (var change in changes)
        {
            if (change.Change.PreviousReference is { } previous)
            {
                await auditWriter.WriteAsync(new ApplicationAuditEntry(actorUserId, "secrets.unbind", PluginInstanceEntityType, instanceId,
                    new { workload = change.WorkloadId, field = change.Change.Field, reference = previous }), cancellationToken).ConfigureAwait(false);
            }
            if (change.Change.CurrentReference is { } current)
            {
                await auditWriter.WriteAsync(new ApplicationAuditEntry(actorUserId, "secrets.bind", PluginInstanceEntityType, instanceId,
                    new { workload = change.WorkloadId, field = change.Change.Field, reference = current }), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task RefuseParametersBeyondConsentAsync(
        string pluginTypeId,
        IReadOnlyDictionary<string, string?>? deploymentParameters,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? deployment,
        CancellationToken ct)
    {
        if (consentEnforcer is null || workloadLifecycle is null || deployment is null || deploymentParameters is not { Count: > 0 })
            return;

        var judged = await consentEnforcer.JudgeInstallAsync(
            pluginTypeId, WorkloadDeploymentParameters.FilterAmbiguousRestoreBindings(deployment, deploymentParameters), ct)
            .ConfigureAwait(false);
        if (judged is { Outcome: Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome.NotAccepted
                or Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome.Refused })
            throw new PluginWorkloadConsentNotCoveredException(pluginTypeId, judged.Uncovered, judged.Message);
    }

    private async Task<IReadOnlySet<string>> MaterializeAndApplyDeploymentParametersAsync(
        Reeve.Workloads.Abstractions.IWorkloadLifecycleService lifecycle,
        Guid instanceId,
        IReadOnlyDictionary<string, string?>? deploymentParameters,
        Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? resolvedDeployment,
        IReadOnlyDictionary<string, WorkloadSecretBindingPolicy.EffectiveParameters> candidates)
    {
        var deployment = resolvedDeployment;
        if (deployment is null && deploymentParameters is { Count: > 0 })
            logger.LogWarning(
                "Plugin instance {InstanceId} was created with deployment parameters, but no deployment manifest is available; the values cannot be applied.",
                instanceId);
        var carriesParameters = deploymentParameters is { Count: > 0 };
        var materializeParameters = deployment is not null && carriesParameters
            ? WorkloadDeploymentParameters.FilterAmbiguousRestoreBindings(deployment, deploymentParameters!)
            : null;

        var materialized = false;
        try
        {
            materialized = consentEnforcer is not null
                && (await consentEnforcer.MaterializeAsync(
                    instanceId,
                    materializeParameters ?? NoDeploymentParameters,
                    suppressReconcileNudge: materializeParameters is not null,
                    CancellationToken.None).ConfigureAwait(false)).Outcome
                    == Reeve.Infrastructure.Workloads.Consent.WorkloadConsentMaterializeOutcome.Materialized;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Materializing deployment workloads for created plugin instance {InstanceId} failed (best-effort); the consent enforcer will converge them.",
                instanceId);
        }

        if (!materialized)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        if (deployment is null)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        if (!carriesParameters)
            return new HashSet<string>(StringComparer.Ordinal);

        return await WorkloadDeploymentParameters.ApplyDeploymentParametersAsync(
            workloadInstanceRepository, lifecycle, instanceId, deployment,
            deploymentParameters!, candidates, logger, CancellationToken.None).ConfigureAwait(false);
    }

    private static readonly IReadOnlyDictionary<string, string?> NoDeploymentParameters =
        new Dictionary<string, string?>(StringComparer.Ordinal);

    public async Task<PluginInstanceResponse> UpdateInstanceAsync(
        Guid actorUserId,
        Guid instanceId,
        UpdatePluginInstanceRequest request,
        CancellationToken ct,
        IReadOnlyCollection<string>? additionalSensitiveFieldNames = null,
        CapabilityCaller caller = CapabilityCaller.Actor)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, ct);

        var instance = await RequireManageableInstanceAsync(instanceId, ct);
        RefuseWhileDeleting(instance);
        if (request.IsEnabled is { } requestedEnabled && requestedEnabled != instance.IsEnabled)
            capabilities.Ensure(CapabilitySwitches.PluginInstall, caller, "Enabling or disabling a plugin instance is refused.");

        var factory = pluginRegistry.Find(instance.PluginTypeId);
        var now = systemClock.UtcNow;

        if (factory is not null)
        {
            EnforceRequiredFields(factory.ConfigurationSchema, request.Config);
            EnforceFieldTypes(factory.ConfigurationSchema, request.Config);
            EnforceTextFieldValueConstraints(factory.ConfigurationSchema, request.Config);
        }
        if (request.Config is { Count: > 0 })
            PluginConfigHosts.RefuseInvalidOwnerValues(await RequestedHostTokensAsync(instance.PluginTypeId, factory, ct), request.Config);

        instance.UpdateDisplayName(request.DisplayName, now);

        if (NormaliseOverride(additionalSensitiveFieldNames) is { } addedNames)
        {
            instance.SetSensitiveFieldNamesJson(PluginSensitiveFields.Merge(instance.SensitiveFieldNamesJson, addedNames), now);
        }

        var recordedSensitiveNames = PluginSensitiveFields.Union(null, instance.SensitiveFieldNamesJson);
        IReadOnlyDictionary<string, string> configToSave = request.Config;
        IReadOnlyDictionary<string, string> priorRawConfig = new Dictionary<string, string>();
        await using (var transaction = await dbContext.Database.BeginTransactionAsync(ct))
        {
            if (request.IsEnabled is true)
                await lifecycleWriter.EnableAsync(instanceId, now, ct);
            else if (request.IsEnabled is false)
                await lifecycleWriter.DisableAsync(instanceId, now, ct);
            await settingsStore.ExecuteCoordinatedWriteAsync(instanceId, async (persistedSensitiveNames, token) =>
            {
                var effectiveSensitiveFields = SecretBearingFields.Of(factory?.ConfigurationSchema,
                    recordedSensitiveNames.Union(persistedSensitiveNames, StringComparer.OrdinalIgnoreCase)).Names.ToArray();
                priorRawConfig = await settingsStore.GetRawInstanceConfigAsync(instanceId, token);
                configToSave = await StripSensitiveMaskAsync(instanceId, request.Config, effectiveSensitiveFields, token);
                IReadOnlyDictionary<string, string> priorReadableConfig = new Dictionary<string, string>();
                if (RequiresReferences)
                    priorReadableConfig = (await settingsStore.GetInstanceConfigForEditAsync(instanceId, token)).Config;
                await ValidateSecretBindingsAsync(actorUserId, configToSave, priorRawConfig,
                    factory?.ConfigurationSchema ?? [], effectiveSensitiveFields, request.Config, token, priorReadableConfig);
                await settingsStore.SaveInstanceConfigAsync(instanceId, configToSave, effectiveSensitiveFields, now, token);
                await dbContext.SaveChangesAsync(token);
                await PluginInstanceConfigRevision.AdvanceAsync(dbContext, instanceId, token);
            }, ct);
            await changeLog.AppendAsync(
                transaction.GetDbTransaction(), [new Reeve.Cluster.ChangeEntry("plugin_instance", instanceId.ToString())], ct);
            await transaction.CommitAsync(ct);
        }
        await dbContext.Entry(instance).ReloadAsync(ct);
        await AuditSecretBindingChangesAsync(actorUserId, instanceId, priorRawConfig, configToSave, CancellationToken.None);

        var enabledStateChanged = request.IsEnabled.HasValue;
        if (enabledStateChanged)
            await EnforceWorkloadHoldAsync(instanceId);
        if (!instance.IsEnabled && pluginInstanceManager.GetHealth(instanceId).Status != PluginHealthStatus.Unknown)
            await pluginInstanceManager.StopInstanceAsync(instanceId, CancellationToken.None);
        else if (request.IsEnabled is true)
            await pluginInstanceManager.WhenStartedAsync(instanceId, instance.PluginTypeId, ct);

        var maskedConfig = await GetMaskedInstanceConfigAsync(instanceId, instance.PluginTypeId, instance.SensitiveFieldNamesJson, ct);
        var health = await ReadHealthAsync(instance, ct);
        var status = await dbContext.IntegrationStatuses.FirstOrDefaultAsync(s => s.PluginInstanceId == instanceId, ct);

        return MapInstanceResponse(
            instance, maskedConfig, health, status,
            installation: await FindInstallationAsync(instance.PluginTypeId, ct));
    }

    private Task<List<Guid>> InstanceSourceIdsAsync(Guid instanceId, CancellationToken ct) =>
        dbContext.DeviceSources.AsNoTracking().Where(source => source.PluginInstanceId == instanceId)
            .Select(source => source.Id).ToListAsync(ct);

    public async Task DeleteInstanceAsync(Guid actorUserId, Guid instanceId, CancellationToken ct, CapabilityCaller caller = CapabilityCaller.Actor)
    {
        capabilities.Ensure(CapabilitySwitches.PluginInstall, caller, "Deleting a plugin instance is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, ct);

        var instance = await RequireManageableInstanceAsync(instanceId, ct);

        await using var updateStart = await HoldUpdateStartAsync(instance, ct);
        if (await activeUpdates.ForInstanceAsync(instanceId, ct) is { } intentId)
        {
            throw PluginUpdateInProgressException.ForInstance(instanceId, intentId);
        }

        var priorMark = instance.DeletionHolder;
        await lifecycleWriter.MarkDeletionAsync(instanceId, updateStart.Token, ct);
        try
        {
            await RefuseWhenMetersReadFromDevicesOfAsync(instance, ct);
            await BeginDeletingAsync(instanceId, updateStart.Token, ct);
        }
        catch
        {
            await ClearDeletionMarkAsync(instanceId, updateStart.Token, priorMark);
            throw;
        }
        try
        {
            await DeleteMarkedInstanceAsync(actorUserId, instance, updateStart.Lost, ct);
        }
        catch (Exception exception)
        {
            var rowRemains = await RecordUnfinishedDeleteAsync(instanceId, exception, updateStart.Token);
            if (!rowRemains || exception is OperationCanceledException or PluginWorkloadTeardownNotConfirmedException or PluginInstanceFeedsUtilityMetersException or PluginInstallFailedException)
                throw;
            throw new PluginInstanceDeleteUnfinishedException(instanceId, exception);
        }
    }

    private async Task DeleteMarkedInstanceAsync(
        Guid actorUserId, PluginInstance instance, CancellationToken markLost, CancellationToken ct)
    {
        var instanceId = instance.Id;
        PluginOperationAbandonedException.ThrowIfLost("stopping the plugin instance for its delete", markLost);

        await pluginInstanceManager.StopInstanceAsync(instanceId, ct);

        await ConfirmWorkloadTeardownWithRetriesAsync(instanceId);

        var afterTeardown = CancellationToken.None;

        var progress = new InstanceDeleteProgress();
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                progress.Locked = false;
                await LogicalDeviceRemoval.RunAtomicallyAsync(dbContext, changeLog,
                    () => RemoveInstanceRowsAsync(instance, progress, afterTeardown), afterTeardown);
                if (progress.Locked) break;
                if (attempt >= 4) throw new InvalidOperationException($"Plugin instance {instanceId} kept gaining device sources while its deletion was locking.");
            }
        }
        catch (Exception exception) when (exception is PluginInstanceFeedsUtilityMetersException
            || LogicalDeviceRemoval.IsMeterSourceRefusal(dbContext, exception))
        {
            dbContext.ChangeTracker.Clear();
            logger.LogWarning(exception,
                "Plugin instance {InstanceId} gained a utility meter on its devices while its delete was stopping it; the delete is refused and the instance stays Deleting.",
                instanceId);
            throw new PluginInstanceFeedsUtilityMetersException(
                instanceId, instance.DisplayName, await MeterNamesOfRefusalAsync(instanceId, exception), keptDisabled: true);
        }
        catch (Exception exception)
        {
            dbContext.ChangeTracker.Clear();
            logger.LogWarning(exception,
                "Plugin instance {InstanceId}: its delete failed after its workloads were torn down; the instance stays Deleting.",
                instanceId);
            throw;
        }

        if (progress.ModelRemovalRecorded) modelJobSignal.Pulse();

        await pluginInstanceManager.ForgetInstanceAsync(instanceId, CancellationToken.None);

        if (progress.RemovedAnyDevice)
        {
            await AutomationModelBlock.ReleaseUnblockedAsync(dbContext, afterTeardown);
            historySweep.Request();
        }

        await deviceAlerts.SyncDevicesAsync(progress.RemovedDeviceIds, afterTeardown);
        await settingsStore.DeleteInstanceConfigAsync(instanceId, afterTeardown);
        if (cacheJanitor is not null)
            await cacheJanitor.ForgetInstanceAsync(instanceId, afterTeardown);
        await auditWriter.WriteAsync(
            new ApplicationAuditEntry(actorUserId, "plugin.uninstalled", PluginInstanceEntityType, instanceId), afterTeardown);
    }

    private sealed class InstanceDeleteProgress
    {
        internal bool Locked { get; set; }

        internal bool RemovedAnyDevice { get; set; }

        internal List<Guid> RemovedDeviceIds { get; } = new();

        internal bool ModelRemovalRecorded { get; set; }
    }

    private async Task<IReadOnlyCollection<Reeve.Cluster.ChangeEntry>> RemoveInstanceRowsAsync(
        PluginInstance instance, InstanceDeleteProgress progress, CancellationToken afterTeardown)
    {
        var instanceId = instance.Id;
        var lockedSourceIds = await InstanceSourceIdsAsync(instanceId, afterTeardown);
        await modelGate.LockForModelChangeAsync(lockedSourceIds, [], afterTeardown);
        var deviceIds = await dbContext.DeviceSources.AsNoTracking()
            .Where(source => source.PluginInstanceId == instanceId)
            .Select(source => EF.Property<Guid>(source, "LogicalDeviceId")).Distinct().ToListAsync(afterTeardown);
        foreach (var deviceId in deviceIds.Order())
            await dbContext.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM core.logical_devices WHERE \"Id\" = {deviceId} FOR UPDATE", afterTeardown);
        if (!(await InstanceSourceIdsAsync(instanceId, afterTeardown)).All(lockedSourceIds.Contains)) return [];
        progress.Locked = true;
        await RefuseWhenMetersReadFromDevicesOfAsync(instance, afterTeardown);

        var logicalDevices = await dbContext.LogicalDevices
            .Include(d => d.Sources)
            .Where(d => d.Sources.Any(s => s.PluginInstanceId == instanceId))
            .ToListAsync(afterTeardown);

        foreach (var logicalDevice in logicalDevices.OrderBy(device => device.Id))
        {
            await RemoveInstanceSourcesFromDeviceAsync(logicalDevice, instanceId, progress, afterTeardown);
        }

        var integrationStatus = await dbContext.IntegrationStatuses
            .FirstOrDefaultAsync(s => s.PluginInstanceId == instanceId, afterTeardown);
        if (integrationStatus is not null)
        {
            dbContext.IntegrationStatuses.Remove(integrationStatus);
        }

        var releasedExposure = await SqlDeviceExposureMetadataStore.ReleasePluginInstanceAsync(dbContext, instanceId, progress.RemovedDeviceIds, systemClock.UtcNow, afterTeardown);

        await AlertDeliverySinks.ForgetAsync(dbContext, instanceId, systemClock.UtcNow, afterTeardown);
        dbContext.PluginInstances.Remove(instance);

        var otherInstancesOfType = await dbContext.PluginInstances
            .AnyAsync(pi => pi.PluginTypeId == instance.PluginTypeId && pi.Id != instanceId, afterTeardown);
        var typeStaysInstalled = await dbContext.PluginInstallations
            .AnyAsync(i => i.PluginTypeId == instance.PluginTypeId, afterTeardown);
        if (!otherInstancesOfType && !typeStaysInstalled)
        {
            var allGrants = await dbContext.PluginGrants.ToListAsync(afterTeardown);
            var grants = DeploymentGrantPrecedence.Order(allGrants, instance.PluginTypeId);
            if (grants.Count > 0)
                dbContext.PluginGrants.RemoveRange(grants);

            await consentStore.RemoveAsync(instance.PluginTypeId, afterTeardown);
        }

        await dbContext.SaveChangesAsync(afterTeardown);
        return [.. releasedExposure.Select(id => new Reeve.Cluster.ChangeEntry("matter_bridge", id.ToString()))];
    }

    private async Task RemoveInstanceSourcesFromDeviceAsync(
        LogicalDevice logicalDevice, Guid instanceId, InstanceDeleteProgress progress, CancellationToken afterTeardown)
    {
        var sourcesToRemove = logicalDevice.Sources.Where(s => s.PluginInstanceId == instanceId).ToList();
        var now = systemClock.UtcNow > logicalDevice.UpdatedAtUtc ? systemClock.UtcNow : logicalDevice.UpdatedAtUtc;

        if (logicalDevice.Sources.Count == sourcesToRemove.Count)
        {
            var sourceIds = logicalDevice.Sources.Select(s => s.Id).ToList();
            dbContext.DeviceCurrentStates.RemoveRange(await dbContext.DeviceCurrentStates.Where(s => sourceIds.Contains(s.DeviceSourceId)).ToListAsync(afterTeardown));
            dbContext.DeviceCapabilities.RemoveRange(await dbContext.DeviceCapabilities.Where(c => c.LogicalDeviceId == logicalDevice.Id).ToListAsync(afterTeardown));
            await dbContext.DeviceCommandLogs.Where(c => c.LogicalDeviceId == logicalDevice.Id).ExecuteDeleteAsync(afterTeardown);
            dbContext.DeviceCloudExposures.RemoveRange(await dbContext.DeviceCloudExposures.Where(m => m.LogicalDeviceId == logicalDevice.Id).ToListAsync(afterTeardown));
            dbContext.DeviceAccessOverrides.RemoveRange(await dbContext.DeviceAccessOverrides.Where(o => o.LogicalDeviceId == logicalDevice.Id).ToListAsync(afterTeardown));
            dbContext.DeviceAccessTimeWindows.RemoveRange(await dbContext.DeviceAccessTimeWindows.Where(w => w.LogicalDeviceId == logicalDevice.Id).ToListAsync(afterTeardown));
            await LogicalDeviceRemoval.DeleteMergeSuggestionsAsync(dbContext, logicalDevice.Id, afterTeardown);

            await LogicalDeviceRemoval.RemoveAsync(dbContext, logicalDevice, afterTeardown);
            progress.RemovedAnyDevice = true;
            progress.RemovedDeviceIds.Add(logicalDevice.Id);
        }
        else
        {
            foreach (var source in sourcesToRemove.OrderBy(source => source.Id))
            {
                await modelGate.RecordSourceRemovedInTransactionAsync(logicalDevice.Id, source.Id, afterTeardown);
                progress.ModelRemovalRecorded = true;
                dbContext.DeviceSources.Remove(logicalDevice.DetachSource(source.Id, now));
            }
        }
    }

    private async Task<IReadOnlyList<string>> MeterNamesOfRefusalAsync(Guid instanceId, Exception exception)
    {
        if (exception is PluginInstanceFeedsUtilityMetersException refusal)
            return refusal.MeterNames;
        try
        {
            return await LogicalDeviceRemoval.MetersReadingFromAsync(dbContext, DevicesOnlyFedBy(instanceId), CancellationToken.None);
        }
        catch (Exception lookup)
        {
            logger.LogWarning(lookup, "The utility meters that refused the delete of plugin instance {InstanceId} could not be listed.", instanceId);
            return [];
        }
    }

    private async Task ClearDeletionMarkAsync(Guid instanceId, string holder, string? priorMark)
    {
        try
        {
            await lifecycleWriter.ClearDeletionMarkAsync(instanceId, holder, priorMark, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "The deletion mark of plugin instance {InstanceId} could not be cleared; it lapses with the update-start mutex of the delete.",
                instanceId);
        }
    }

    private async Task BeginDeletingAsync(Guid instanceId, string holder, CancellationToken ct)
    {
        if (!await lifecycleWriter.BeginDeletingAsync(instanceId, holder, systemClock.UtcNow, ct))
            throw new PluginInstanceNotFoundException(instanceId);
    }

    private async Task<bool> RecordUnfinishedDeleteAsync(Guid instanceId, Exception exception, string holder)
    {
        var rowRemains = true;
        var cause = exception is OperationCanceledException ? "The delete was cancelled before it finished." : exception.Message;
        try
        {
            dbContext.ChangeTracker.Clear();
            rowRemains = await lifecycleWriter.RecordDeletionCauseAsync(instanceId, cause, holder, systemClock.UtcNow, CancellationToken.None);
        }
        catch (Exception recordFault)
        {
            logger.LogError(recordFault,
                "The cause of the unfinished delete of plugin instance {InstanceId} could not be recorded; the instance stays Deleting and disabled.",
                instanceId);
        }

        if (rowRemains)
            await EnforceWorkloadHoldAsync(instanceId);
        return rowRemains;
    }

    private IQueryable<Guid> DevicesOnlyFedBy(Guid instanceId) =>
        dbContext.LogicalDevices
            .Where(device => device.Sources.Any(source => source.PluginInstanceId == instanceId)
                && device.Sources.All(source => source.PluginInstanceId == instanceId))
            .Select(device => device.Id);

    private async Task RefuseWhenMetersReadFromDevicesOfAsync(PluginInstance instance, CancellationToken ct)
    {
        var meters = await LogicalDeviceRemoval.MetersReadingFromAsync(dbContext, DevicesOnlyFedBy(instance.Id), ct);
        if (meters.Count > 0)
            throw new PluginInstanceFeedsUtilityMetersException(instance.Id, instance.DisplayName, meters);
    }

    private async Task<Reeve.Infrastructure.Cluster.Mutex.IClusterMutex> HoldUpdateStartAsync(PluginInstance instance, CancellationToken ct)
    {
        return await distributedLockProvider.TryAcquireAsync(PluginInstallLocks.UpdateStartLockKey(instance.PluginTypeId), ct)
            ?? throw PluginUpdateInProgressException.UpdateStartHeldForInstance(instance.Id);
    }

    internal const int TeardownConfirmAttempts = 3;

    private async Task ConfirmWorkloadTeardownWithRetriesAsync(Guid instanceId)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await ConfirmWorkloadTeardownAsync(instanceId, CancellationToken.None);
                return;
            }
            catch (Exception exception) when (attempt < TeardownConfirmAttempts)
            {
                LogWorkloadTeardownNotConfirmed(logger, exception, instanceId, attempt);
            }
        }
    }

    private async Task ConfirmWorkloadTeardownAsync(Guid instanceId, CancellationToken ct)
    {
        Exception? teardownFault = null;

        if (workloadLifecycle is not null)
        {
            try
            {
                await workloadLifecycle.BeginUninstallAsync(instanceId, WorkloadRetention.RetainAll, ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                teardownFault = exception;
            }
        }

        var rows = await workloadsDbContext.WorkloadInstances.AsNoTracking()
            .Where(workload => workload.GroupInstanceId == instanceId)
            .Select(workload => new { workload.Id, workload.State })
            .ToListAsync(ct);
        var stranded = rows.Where(row => row.State != WorkloadInstanceState.Terminating).Select(row => row.Id).ToList();
        if (stranded.Count == 0)
        {
            return;
        }

        logger.LogWarning(
            teardownFault,
            "Workload teardown for plugin instance {InstanceId} left {StrandedCount} of {RowCount} row(s) short of "
            + "Terminating; the uninstall is refused and the instance kept.",
            instanceId, stranded.Count, rows.Count);
        throw new PluginWorkloadTeardownNotConfirmedException(instanceId, stranded, rows.Count, teardownFault);
    }

    public const string TypeUninstalledAuditEvent = "plugin.type.uninstalled";

    public async Task<PluginUninstallResponse> UninstallTypeAsync(Guid actorUserId, string pluginTypeId, CancellationToken ct, CapabilityCaller caller = CapabilityCaller.Actor)
    {
        capabilities.Ensure(CapabilitySwitches.PluginInstall, caller, "Uninstalling a plugin type is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, ct);

        if (!PluginTypeIdForm.IsCanonical(pluginTypeId) || PlatformOwnedPluginInstance.IsPlatformOwned(pluginTypeId))
        {
            throw new PluginTypeNotFoundException(pluginTypeId);
        }

        var blocking = await dbContext.PluginInstances
            .Where(pi => pi.PluginTypeId == pluginTypeId)
            .OrderBy(pi => pi.DisplayName)
            .Select(pi => pi.DisplayName)
            .ToListAsync(ct);
        if (blocking.Count > 0)
        {
            throw new PluginTypeHasInstancesException(pluginTypeId, blocking);
        }

        var installations = await dbContext.PluginInstallations
            .Where(i => i.PluginTypeId == pluginTypeId)
            .ToListAsync(ct);
        if (installations.Count == 0)
        {
            throw new PluginTypeNotFoundException(pluginTypeId);
        }

        var freedArtifacts = await FreedArtifactsAsync(installations, ct);

        dbContext.PluginInstallations.RemoveRange(installations);
        var hasTombstone = await dbContext.PluginUninstallTombstones
            .AnyAsync(tombstone => tombstone.TypeId == pluginTypeId, ct);
        if (!hasTombstone)
        {
            dbContext.PluginUninstallTombstones.Add(
                new PluginUninstallTombstone(pluginTypeId));
        }

        var allGrants = await dbContext.PluginGrants.ToListAsync(ct);
        var grants = DeploymentGrantPrecedence.Order(allGrants, pluginTypeId);
        if (grants.Count > 0)
        {
            dbContext.PluginGrants.RemoveRange(grants);
        }

        var poolAssignments = await dbContext.PluginPoolAssignments
            .Where(a => a.PluginTypeId == pluginTypeId)
            .ToListAsync(ct);
        if (poolAssignments.Count > 0)
        {
            dbContext.PluginPoolAssignments.RemoveRange(poolAssignments);
        }

        var subscriptions = await dbContext.PluginAutoUpdateSubscriptions
            .Where(s => s.PluginTypeId == pluginTypeId)
            .ToListAsync(ct);
        if (subscriptions.Count > 0)
        {
            dbContext.PluginAutoUpdateSubscriptions.RemoveRange(subscriptions);
        }

        await consentStore.RemoveAsync(pluginTypeId, ct);
        dbContext.AuditEntries.Add(Auditing.AuditWriter.Entity(
            new ApplicationAuditEntry(actorUserId, TypeUninstalledAuditEvent, "PluginInstallation", null, new { pluginTypeId = pluginTypeId }),
            systemClock.UtcNow));
        await dbContext.SaveChangesAsync(ct);

        Task<Runtime.BlockRetirementOutcome>? retirement = null;
        using (await activationGate.EnterAsync(pluginTypeId, CancellationToken.None))
        {
            artifactDeleter?.TryDeleteInstalledArtifact(pluginTypeId);

            pluginRegistry.Unregister(pluginTypeId);
            pluginRegistry.ClearInstanceless(pluginTypeId);
            pooledTypeRelease?.Release(pluginTypeId);
            retirement = blockRetirements?.Begin(pluginTypeId);

            runtimeRecords.ForgetPartSwaps(pluginTypeId);
            if (alertSubscribers is not null)
                await alertSubscribers.WithdrawOwnedAsync(pluginTypeId);
        }

        try
        {
            using var reclaimDeadline = new CancellationTokenSource(PluginRetentionHold.DetachedReclaimDeadline);
            await DeleteFreedArtifactObjectsAsync(actorUserId, freedArtifacts, reclaimDeadline.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Reclaiming the stored artifacts of uninstalled plugin type '{PluginTypeId}' failed; the objects stay in storage.",
                LogValue.Safe(pluginTypeId));
        }

        return retirement is null
            ? new PluginUninstallResponse("none", [])
            : UninstallAnswer(await retirement.WaitAsync(ct));
    }

    private static PluginUninstallResponse UninstallAnswer(Runtime.BlockRetirementOutcome outcome) =>
        new(
            outcome.Result switch
            {
                Runtime.BlockRetirementResult.Removed => "removed",
                Runtime.BlockRetirementResult.Ended => "ended",
                _ => "kept",
            },
            outcome.Runs.Select(run => new PluginUninstallLiveRunResponse(run.ExecutionId, run.WorkflowId, run.WorkflowName, run.Status.ToString()))
                .ToList())
        {
            Reason = outcome.Reason,
        };

    private async Task<List<(string Digest, Guid RepositoryId, string PluginTypeId)>> FreedArtifactsAsync(
        IReadOnlyCollection<PluginInstallation> installations, CancellationToken ct)
    {
        var freed = new List<(string Digest, Guid RepositoryId, string PluginTypeId)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var installation in installations)
        {
            AddFreedArtifact(freed, seen, installation.ArtifactSha256, installation.RepositoryId, installation.PluginTypeId);
        }

        foreach (var repository in installations.GroupBy(i => i.RepositoryId))
        {
            var (releases, thisTypeRows) =
                await PluginArtifactRetention.ReadReleasesAsync(dbContext, repository.Key, repository.First().PluginTypeId.Trim(), ct);
            var namedByOthers = await PluginArtifactRetention.DigestsOfOtherReleasesAsync(dbContext, thisTypeRows, ct);
            foreach (var release in releases)
            {
                AddFreedArtifact(freed, seen, release.Digest, repository.Key, repository.First().PluginTypeId);
            }

            freed.RemoveAll(f => f.RepositoryId == repository.Key
                && PluginArtifactStore.TryNormalizeDigest(f.Digest, out var d) && namedByOthers.Contains(d));
        }

        return freed;
    }

    private static void AddFreedArtifact(
        List<(string Digest, Guid RepositoryId, string PluginTypeId)> freed,
        HashSet<string> seen,
        string? digest,
        Guid repositoryId,
        string pluginTypeId)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return;
        }

        var key = PluginArtifactStore.TryNormalizeDigest(digest, out var normalized) ? normalized : digest;
        if (seen.Add(key))
        {
            freed.Add((digest, repositoryId, pluginTypeId));
        }
    }

    internal async Task DeleteFreedArtifactObjectsAsync(
        Guid actorUserId,
        IReadOnlyCollection<(string Digest, Guid RepositoryId, string PluginTypeId)> freedArtifacts,
        CancellationToken ct)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var freed = freedArtifacts.ToList();
        for (var i = 0; i < freed.Count; i++)
        {
            try
            {
                await ReclaimFreedArtifactAsync(actorUserId, freed[i].Digest, freed[i].RepositoryId, freed[i].PluginTypeId, elapsed, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                logger.LogWarning(
                    "Plugin uninstall: the artifact reclaim ran out of time; {Count} stored artifacts stay in storage.", freed.Count - i);
                foreach (var (digest, _, pluginTypeId) in freed.Skip(i))
                {
                    await RecordRetainedArtifactAsync(actorUserId, pluginTypeId, digest, ReclaimDeadlinePassedReason);
                }

                return;
            }
        }
    }

    private async Task ReclaimFreedArtifactAsync(
        Guid actorUserId, string digest, Guid repositoryId, string pluginTypeId,
        System.Diagnostics.Stopwatch elapsed, CancellationToken ct)
    {
        if (await dbContext.PluginInstallations.AnyAsync(i => i.ArtifactSha256 == digest, ct))
        {
            return;
        }

        var lastWrittenUtc = await artifactStore.GetLastWrittenUtcAsync(digest, ct);
        if (lastWrittenUtc is null || systemClock.UtcNow - lastWrittenUtc.Value < ArtifactRetentionGracePeriod)
        {
            return;
        }

        await using var installLock = await PluginRetentionHold.AcquireAsync(
            distributedLockProvider,
            PluginInstallLocks.InstallLockKey(repositoryId, pluginTypeId),
            elapsed,
            PluginRetentionHold.BudgetOf(pluginsOptions.CurrentValue),
            logger,
            ct);

        if (installLock is null)
        {
            logger.LogWarning(
                "Plugin uninstall: the install lock of '{PluginTypeId}' stayed taken, so the stored artifact {ArtifactSha256} stays in storage.",
                pluginTypeId, digest);
            await RecordRetainedArtifactAsync(actorUserId, pluginTypeId, digest, InstallLockHeldReason);
            return;
        }

        if (await dbContext.PluginInstallations.AnyAsync(i => i.ArtifactSha256 == digest, ct))
        {
            return;
        }

        if (installLock.Lost.IsCancellationRequested)
        {
            await RecordRetainedArtifactAsync(actorUserId, pluginTypeId, digest, InstallLockHeldReason);
            return;
        }

        try
        {
            await artifactStore.DeleteAsync(digest, ct);
        }
        catch (ObjectStorageMigrationInProgressException)
        {
            await RecordRetainedArtifactAsync(
                actorUserId, pluginTypeId, digest,
                PluginArtifactStoreMigratingException.ArtifactStoreMigratingReason);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Deleting the stored artifact {ArtifactSha256} of uninstalled plugin type '{PluginTypeId}' failed; the object stays in storage.",
                digest, pluginTypeId);
            await RecordRetainedArtifactAsync(actorUserId, pluginTypeId, digest, ArtifactDeleteFailedReason);
        }
    }

    private Task RecordRetainedArtifactAsync(Guid actorUserId, string pluginTypeId, string digest, string reason)
        => auditWriter.WriteAsync(
            new ApplicationAuditEntry(
                actorUserId, ArtifactRetainedAuditAction, "PluginInstallation", null,
                new { pluginTypeId, artifactSha256 = digest, reason }),
            CancellationToken.None);

    private async Task EnforceWorkloadHoldAsync(Guid instanceId)
    {
        if (consentEnforcer is null)
            return;
        try
        {
            await consentEnforcer.EnforceInstanceAsync(instanceId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Enforcing the workload hold of plugin instance {InstanceId} after an enable change failed.", instanceId);
        }
    }

    public async Task<PluginInstanceResponse> SetEnabledAsync(Guid actorUserId, Guid instanceId, bool enabled, CancellationToken ct, CapabilityCaller caller = CapabilityCaller.Actor)
    {
        capabilities.Ensure(CapabilitySwitches.PluginInstall, caller, "Enabling or disabling a plugin instance is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, ct);

        var instance = await RequireManageableInstanceAsync(instanceId, ct);
        if (enabled)
            RefuseWhileDeleting(instance);

        if (enabled)
            await lifecycleWriter.EnableAsync(instanceId, systemClock.UtcNow, ct);
        else
            await lifecycleWriter.DisableAsync(instanceId, systemClock.UtcNow, ct);
        await dbContext.Entry(instance).ReloadAsync(ct);

        await EnforceWorkloadHoldAsync(instanceId);
        if (!enabled)
            await pluginInstanceManager.StopInstanceAsync(instanceId, CancellationToken.None);
        else
            await pluginInstanceManager.WhenStartedAsync(instanceId, instance.PluginTypeId, ct);

        var maskedConfig = await GetMaskedInstanceConfigAsync(instanceId, instance.PluginTypeId, instance.SensitiveFieldNamesJson, ct);
        var health = await ReadHealthAsync(instance, ct);
        var status = await dbContext.IntegrationStatuses.FirstOrDefaultAsync(s => s.PluginInstanceId == instanceId, ct);

        return MapInstanceResponse(
            instance, maskedConfig, health, status,
            installation: await FindInstallationAsync(instance.PluginTypeId, ct));
    }

    public async Task<IntegrationResyncResponse> TriggerResyncAsync(Guid actorUserId, Guid instanceId, CancellationToken ct)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, ct);

        await EnsureManageableInstanceExistsAsync(instanceId, ct);

        var inputPlugin = pluginInstanceManager.GetInputPlugin(instanceId);
        if (inputPlugin is null)
        {
            throw await poolHostRefusals.ForInstanceAsync(instanceId, null, ct) is { } refusal
                ? new PluginInstanceNotPoolHostException(refusal.Message)
                : new PluginNotInputException(instanceId);
        }

        var now = systemClock.UtcNow;
        await Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolForwardRefusals.RunAsync(
            () => inputPlugin.TriggerResyncAsync(ct),
            exception => new PluginInstanceForwardRefusedException(exception.Code, exception.Message));

        return new IntegrationResyncResponse(now, "Accepted");
    }

    public async Task<PluginReloadResponse> ReloadInstanceAsync(Guid actorUserId, Guid instanceId, CancellationToken ct)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, ct);

        var instance = await RequireManageableInstanceAsync(instanceId, ct);
        RefuseWhileDeleting(instance);

        return pluginInstanceManager.GetPlugin(instanceId) is PooledRemotePlugin remote
            ? await ReloadAtHostAsync(remote, actorUserId, instanceId, ct)
            : await ReloadHereAsync(actorUserId, instance, ct);
    }

    public async Task<PluginReloadResponse> ReloadInstanceHereAsync(Guid actorUserId, Guid instanceId, CancellationToken ct)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, ct);

        var instance = await RequireManageableInstanceAsync(instanceId, ct);
        RefuseWhileDeleting(instance);

        return await ReloadHereAsync(actorUserId, instance, ct);
    }

    private static async Task<PluginReloadResponse> ReloadAtHostAsync(PooledRemotePlugin remote, Guid actorUserId, Guid instanceId, CancellationToken ct)
    {
        try
        {
            return await remote.CallAsync(
                PoolForwardTargets.InstanceReload,
                new InstanceReloadRequest(actorUserId),
                PoolForwardJsonContext.Default.InstanceReloadRequest,
                PoolForwardJsonContext.Default.PluginReloadResponse,
                PoolForwardBudget.Reload,
                ct);
        }
        catch (PooledPluginCallException exception) when (InstanceReloadCodes.IsRefusal(exception))
        {
            throw InstanceReloadCodes.Refusal(exception, instanceId);
        }
    }

    private async Task<PluginReloadResponse> ReloadHereAsync(Guid actorUserId, PluginInstance instance, CancellationToken ct)
    {
        var instanceId = instance.Id;
        var pluginTypeId = instance.PluginTypeId;
        var replicaId = replicaIdentity.ReplicaId;
        var reloadedAtUtc = systemClock.UtcNow;

        var snapshot = pluginInstanceManager.GetHealthSnapshot(instanceId);
        var assemblyPath = snapshot.AssemblyPath;
        var fromSha = assemblyPath is not null ? pluginInstanceManager.GetLoadedAssemblySha(assemblyPath) : null;
        var toSha = assemblyPath is not null
            ? await PluginAssemblyShaHasher.TryComputeAsync(assemblyPath, ct)
            : null;

        await auditWriter.WriteAsync(new ApplicationAuditEntry(
            actorUserId,
            "plugin.reload.requested",
            PluginInstanceEntityType,
            instanceId,
            new
            {
                instanceId,
                assemblyPath,
                fromSha,
                toSha,
                fromVersion = (string?)null,
                toVersion = (string?)null,
                initiatedBy = actorUserId,
            }), ct);

        var stopwatch = Stopwatch.StartNew();

        try
        {
            await pluginInstanceManager.ReloadPluginInstanceAsync(instanceId, ct);
        }
        catch (PluginInstanceNotRunningException)
        {
            stopwatch.Stop();
            var supervised = pluginInstanceManager.IsSupervised(instanceId);
            var refusal = supervised ? null : await poolHostRefusals.ForInstanceAsync(instanceId, pluginTypeId, ct);
            await auditWriter.WriteAsync(new ApplicationAuditEntry(
                actorUserId,
                "plugin.reload.failed",
                PluginInstanceEntityType,
                instanceId,
                new { instanceId, reason = refusal?.Message ?? $"Plugin instance '{instanceId}' is not running." }), ct);

            if (refusal is not null)
            {
                throw new PluginInstanceNotPoolHostException(refusal.Message);
            }

            throw new PluginInstanceNotReloadableException(
                instance.IsEnabled
                    ? (supervised
                        ? $"Plugin instance '{instanceId}' is not running. Check its health for the reason."
                        : $"Plugin instance '{instanceId}' is not running on this replica. Check its health for the reason.")
                    : $"Plugin instance '{instanceId}' is not running. Enable it before attempting reload.");
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            await auditWriter.WriteAsync(new ApplicationAuditEntry(
                actorUserId,
                "plugin.reload.failed",
                PluginInstanceEntityType,
                instanceId,
                new { instanceId, reason = ex.Message }), ct);
            throw;
        }

        stopwatch.Stop();

        if (!pluginInstanceManager.IsSupervised(instanceId) && !pluginInstanceManager.IsInstanceRunning(instanceId))
        {
            await auditWriter.WriteAsync(new ApplicationAuditEntry(
                actorUserId,
                "plugin.reload.failed",
                PluginInstanceEntityType,
                instanceId,
                new { instanceId, reason = $"Plugin instance '{instanceId}' was disabled or removed before it could be reloaded." }), ct);

            throw new PluginInstanceNotReloadableException(
                $"Plugin instance '{instanceId}' was disabled or removed before it could be reloaded; nothing was reloaded.");
        }

        if (assemblyPath is not null)
            assemblyChangeStore.ClearPendingSha(assemblyPath);

        var newSha = assemblyPath is not null ? pluginInstanceManager.GetLoadedAssemblySha(assemblyPath) : null;
        await auditWriter.WriteAsync(new ApplicationAuditEntry(
            actorUserId,
            "plugin.reload.completed",
            PluginInstanceEntityType,
            instanceId,
            new { instanceId, durationMs = stopwatch.ElapsedMilliseconds, newSha }), ct);

        return new PluginReloadResponse(
            instanceId,
            pluginTypeId,
            replicaId,
            reloadedAtUtc,
            PluginReloadMessages.MultiReplicaNote,
            systemClock.UtcNow);
    }

    public async Task<PluginReloadPreviewResponse> GetReloadPreviewAsync(Guid actorUserId, Guid instanceId, CancellationToken ct)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, ct);

        var instance = await RequireManageableInstanceAsync(instanceId, ct);

        var (buildKnown, loadedSha, pendingSha) = await ReadBuildAsync(instance, ct);

        string? fromVersion = null;
        string? toVersion = null;

        var affectedDevices = await dbContext.LogicalDevices
            .Where(d => d.Sources.Any(s => s.PluginInstanceId == instanceId))
            .Select(d => new AffectedDeviceDto(d.Id, d.FriendlyName))
            .ToListAsync(ct);

        return new PluginReloadPreviewResponse(buildKnown, loadedSha, pendingSha, fromVersion, toVersion, affectedDevices);
    }

    private async Task<(bool BuildKnown, string? LoadedSha, string? PendingSha)> ReadBuildAsync(PluginInstance instance, CancellationToken ct)
    {
        if (pluginInstanceManager.GetPlugin(instance.Id) is Reeve.Infrastructure.Plugins.Pools.Supervision.GrainPooledInstance supervised)
        {
            return (true, supervised.LoadedSha, null);
        }

        if (pluginInstanceManager.GetPlugin(instance.Id) is PooledRemotePlugin remote)
        {
            return await ReadBuildAtHostAsync(remote, instance.Id, ct);
        }

        var hostedElsewhere = !pluginInstanceManager.IsInstanceRunning(instance.Id)
            && await poolHostRefusals.ForInstanceAsync(instance.Id, instance.PluginTypeId, ct) is not null;
        return hostedElsewhere ? (false, null, null) : ReadBuildHere(instance.Id);
    }

    private (bool BuildKnown, string? LoadedSha, string? PendingSha) ReadBuildHere(Guid instanceId)
    {
        var assemblyPath = pluginInstanceManager.GetHealthSnapshot(instanceId).AssemblyPath;
        return assemblyPath is null
            ? (true, null, null)
            : (true, pluginInstanceManager.GetLoadedAssemblySha(assemblyPath), assemblyChangeStore.GetPendingSha(assemblyPath));
    }

    private static async Task<(bool BuildKnown, string? LoadedSha, string? PendingSha)> ReadBuildAtHostAsync(
        PooledRemotePlugin remote, Guid instanceId, CancellationToken ct)
    {
        try
        {
            var answer = await remote.CallAsync(
                PoolForwardTargets.ReloadPreviewRead,
                new Reeve.PluginHost.Protocol.Plugins.InstanceRef(instanceId),
                Reeve.PluginHost.Protocol.Plugins.PoolPluginJson.Default.InstanceRef,
                PoolForwardJsonContext.Default.ReloadPreviewBuildAnswer,
                Reeve.PluginHost.Protocol.PoolDeadlines.Call,
                ct);
            return (true, answer.LoadedSha, answer.PendingSha);
        }
        catch (Exception exception) when (!(exception is OperationCanceledException && ct.IsCancellationRequested))
        {
            return (false, null, null);
        }
    }

    private async Task<PluginInstallation?> FindInstallationAsync(string pluginTypeId, CancellationToken ct)
        => PluginInstallationPrecedence.Pick(
            await dbContext.PluginInstallations.AsNoTracking().ToListAsync(ct), pluginTypeId);

    private async Task<ComposedPluginHealth> ReadHealthAsync(PluginInstance instance, CancellationToken ct) =>
        (await pluginHealthView.ReadAsync([instance], ct))[instance.Id];

    private (string? LoadedSha, string? PendingSha) BuildOf(Guid instanceId, string? assemblyPath)
    {
        if (assemblyPath is not null)
        {
            return (pluginInstanceManager.GetLoadedAssemblySha(assemblyPath), assemblyChangeStore.GetPendingSha(assemblyPath));
        }

        return pluginInstanceManager.GetPlugin(instanceId) switch
        {
            Reeve.Infrastructure.Plugins.Pools.Supervision.GrainPooledInstance supervised => (supervised.LoadedSha, null),
            PooledRemotePlugin remote => remote.Build,
            _ => (null, null),
        };
    }

    private PluginInstanceResponse MapInstanceResponse(
        PluginInstance instance,
        IReadOnlyDictionary<string, string> config,
        ComposedPluginHealth health,
        IntegrationStatus? status,
        string? manifestJson = null,
        PluginInstallation? installation = null)
    {
        var factory = pluginRegistry.Find(instance.PluginTypeId);

        var snapshot = pluginInstanceManager.GetHealthSnapshot(instance.Id);
        var (loadedSha, pendingSha) = BuildOf(instance.Id, snapshot.AssemblyPath);
        var updateAvailable = loadedSha is not null && pendingSha is not null &&
                              !string.Equals(loadedSha, pendingSha, StringComparison.OrdinalIgnoreCase);

        var restartReason = pluginInstanceManager.GetRequiresRestart(instance.Id);
        var hostUpgradeReason = pluginInstanceManager.GetHostUpgradeRequired(instance.Id);
        var artifactRejectedReason = pluginInstanceManager.GetArtifactRejected(instance.Id);

        return new PluginInstanceResponse(
            instance.Id,
            instance.PluginTypeId,
            factory?.DisplayName ?? instance.PluginTypeId,
            instance.DisplayName,
            instance.IsEnabled,
            health.Status.ToString(),
            status?.LastSuccessfulCheckAtUtc,
            health.Message,
            instance.CreatedAtUtc,
            config,
            (PluginSignatureStatusDto)(int)(installation?.SignatureStatus ?? SignatureStatus.Unknown),
            loadedSha,
            pendingSha,
            updateAvailable,
            BuildInstanceActions(instance.Id),
            RequiresRestart: restartReason is not null,
            RestartReason: restartReason,
            Views: BuildInstanceViews(instance.Id),
            ManifestJson: manifestJson,
            InstalledVersion: installation?.InstalledVersion,
            HealthReplicaId: health.ReplicaId,
            HostUpgradeReason: hostUpgradeReason,
            ArtifactRejectedReason: artifactRejectedReason,
            ReplicaId: replicaIdentity.ReplicaId,
            WaitingForSecret: snapshot.WaitingForSecret,
            SecretWaitReason: snapshot.SecretWaitReason)
        {
            ReplicaHealthStatus = snapshot.CurrentHealth.ToString(),
            ReplicaHealthMessage = snapshot.HealthMessage,
            ReportedAtUtc = health.ReportedAtUtc,
            DeletingSinceUtc = instance.DeletingSinceUtc,
            DeletionCause = instance.DeletionCause,
        };
    }

    private async Task RefuseInstanceDuringOpenCohortAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        var instanceIds = await dbContext.PluginInstances.AsNoTracking()
            .Where(instance => instance.PluginTypeId == pluginTypeId)
            .Select(instance => instance.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (instanceIds.Count == 0)
        {
            return;
        }

        var activeMember = await OpenWorkloadUpdateCohort.FindMemberAsync(
            workloadsDbContext, instanceIds, cancellationToken).ConfigureAwait(false);
        if (activeMember is not null)
        {
            throw PluginUpdateInProgressException.ForPluginType(pluginTypeId, activeMember.Id);
        }
    }

    private async Task<Reeve.Infrastructure.Cluster.Mutex.IClusterMutex> AcquireInstanceCreateLockAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        return await distributedLockProvider.TryAcquireAsync(
                PluginInstallLocks.UpdateStartLockKey(pluginTypeId), cancellationToken)
            .ConfigureAwait(false)
            ?? throw PluginUpdateInProgressException.UpdateStartHeldForPluginType(pluginTypeId);
    }

    private PluginViewDescriptorDto[]? BuildInstanceViews(Guid instanceId)
    {
        var plugin = pluginInstanceManager.GetLoadedOrRemotePlugin(instanceId);
        if (PluginCapabilities.Of<Reeve.PluginAbstractions.Views.IPluginViewProvider>(plugin) is not { } provider)
        {
            return null;
        }

        try
        {
            return provider.Views
                .Select(v => new PluginViewDescriptorDto(v.ViewId, v.Label))
                .ToArray();
        }
        catch (Exception ex)
        {
            logger.LogWarning("Plugin instance {InstanceId} Views getter threw {ExceptionType}; omitting views.",
                instanceId, ex.GetType().Name);
            return null;
        }
    }

    private List<PluginInstanceActionDescriptor> BuildInstanceActions(Guid instanceId)
    {
        var plugin = pluginInstanceManager.GetLoadedOrRemotePlugin(instanceId);
        if (plugin is null)
        {
            return [];
        }

        var actions = new List<PluginInstanceActionDescriptor>();
        if (PluginCapabilities.Has<INotificationSink>(plugin))
        {
            actions.Add(new PluginInstanceActionDescriptor(
                PluginInstanceActionKind.TestNotification, "Send test", []));
        }

        try
        {
            foreach (var entry in flows.Actions(instanceId))
            {
                actions.Add(new PluginInstanceActionDescriptor(
                    PluginInstanceActionKind.Flow, entry.Label, [], ActionId: entry.ActionId)
                {
                    RequiredClientCapability = entry.RequiredClientCapability,
                });
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning("Plugin instance {InstanceId} InstanceActionFlows getter threw {ExceptionType}; omitting flow actions.",
                instanceId, ex.GetType().Name);
        }
        return actions;
    }

    private const string SensitiveMaskSentinel = "***";

    internal async Task ValidateSecretBindingsAsync(Guid actorUserId, IReadOnlyDictionary<string, string> incoming,
        IReadOnlyDictionary<string, string> prior, IReadOnlyCollection<PluginConfigField> schema,
        IReadOnlyCollection<string>? flowSensitiveFields, IReadOnlyDictionary<string, string> submitted, CancellationToken ct,
        IReadOnlyDictionary<string, string>? priorReadable = null)
    {
        RequireSecretReferencesPolicy.ValidateSubmittedValues(submitted,
            SecretBearingFields.Of(schema, flowSensitiveFields).Names, RequiresReferences, secretProviderRegistry,
            prior, priorReadable);
        var changedBindings = SecretReferenceMerge.HasBindingChanges(
            SecretReferenceMerge.WithNullableValues(prior), SecretReferenceMerge.WithNullableValues(incoming));
        if (changedBindings)
            await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.SecretsBind, ct);

        foreach (var pair in incoming.Where(pair => SecretReferenceParser.IsReference(pair.Value)))
            SecretReferenceBindingPolicy.Validate(pair.Value, pair.Key, schema, secretProviderRegistry, flowSensitiveFields);
    }

    private async Task AuditSecretBindingChangesAsync(Guid actorUserId, Guid instanceId,
        IReadOnlyDictionary<string, string> prior, IReadOnlyDictionary<string, string> incoming, CancellationToken ct)
    {
        foreach (var key in prior.Keys.Union(incoming.Keys, StringComparer.OrdinalIgnoreCase))
        {
            prior.TryGetValue(key, out var oldValue);
            incoming.TryGetValue(key, out var newValue);
            if (string.Equals(oldValue, newValue, StringComparison.Ordinal)) continue;
            if (SecretReferenceParser.IsReference(oldValue))
                await auditWriter.WriteAsync(new ApplicationAuditEntry(actorUserId, "secrets.unbind", PluginInstanceEntityType, instanceId, new { field = key, reference = oldValue }), ct);
            if (SecretReferenceParser.IsReference(newValue))
                await auditWriter.WriteAsync(new ApplicationAuditEntry(actorUserId, "secrets.bind", PluginInstanceEntityType, instanceId, new { field = key, reference = newValue }), ct);
        }
    }

    private async Task<IReadOnlyDictionary<string, string>> GetMaskedInstanceConfigAsync(Guid instanceId, string pluginTypeId, string? instanceSensitiveFieldNamesJson, CancellationToken ct)
    {
        var read = await settingsStore.GetInstanceConfigForEditAsync(instanceId, ct);
        var factory = pluginRegistry.Find(pluginTypeId);
        var sensitiveKeys = read.SensitiveFields(SecretBearingFields.Of(factory?.ConfigurationSchema,
            PluginSensitiveFields.Union(null, instanceSensitiveFieldNamesJson)).Names);
        return read.Config.ToDictionary(
            pair => pair.Key,
            pair => sensitiveKeys.Contains(pair.Key) && !string.IsNullOrEmpty(pair.Value)
                && !SecretReferenceParser.IsReference(pair.Value) ? SensitiveMaskSentinel : pair.Value);
    }

    private async Task<IReadOnlyDictionary<string, string>> StripSensitiveMaskAsync(
        Guid instanceId,
        IReadOnlyDictionary<string, string> incoming,
        IReadOnlyCollection<string>? sensitiveFieldNames,
        CancellationToken ct)
    {
        if (sensitiveFieldNames is null || sensitiveFieldNames.Count == 0)
        {
            return incoming;
        }

        var sensitiveKeys = new HashSet<string>(sensitiveFieldNames, StringComparer.OrdinalIgnoreCase);
        var maskedKeys = incoming
            .Where(pair => sensitiveKeys.Contains(pair.Key) && string.Equals(pair.Value, SensitiveMaskSentinel, StringComparison.Ordinal))
            .Select(pair => pair.Key)
            .ToArray();

        if (maskedKeys.Length == 0)
        {
            return incoming;
        }

        var rawExisting = await settingsStore.GetRawInstanceConfigAsync(instanceId, ct);
        var existing = (await settingsStore.GetInstanceConfigForEditAsync(instanceId, ct)).Config;
        var merged = new Dictionary<string, string>(incoming, StringComparer.Ordinal);
        foreach (var key in maskedKeys)
        {
            rawExisting.TryGetValue(key, out var rawPrior);
            existing.TryGetValue(key, out var prior);
            var retention = SecretReferenceMerge.Merge(rawPrior, incoming[key], prior);
            if (!string.IsNullOrEmpty(retention.StoredValue)) merged[key] = retention.StoredValue;
            else merged.Remove(key);
        }

        return merged;
    }

    private static string[]? NormaliseOverride(IReadOnlyCollection<string>? raw)
    {
        if (raw is null)
        {
            return null;
        }
        var filtered = raw
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .ToArray();
        return filtered.Length == 0 ? null : filtered;
    }

    private static string? SerializeSensitiveFieldNames(IReadOnlyCollection<string>? fieldNames)
    {
        var normalised = NormaliseOverride(fieldNames);
        if (normalised is null)
        {
            return null;
        }
        var distinct = normalised
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (distinct.Length == 0)
        {
            return null;
        }
        return JsonSerializer.Serialize(distinct);
    }

    private static void EnforceRequiredFields(
        IReadOnlyCollection<PluginAbstractions.PluginConfigField> schema,
        IReadOnlyDictionary<string, string>? config)
    {
        var missing = PluginConfigRequiredFields.Missing(schema, config);
        if (missing.Count > 0)
        {
            throw new PluginRequiredFieldsMissingException(missing);
        }
    }

    private static void EnforceFieldTypes(
        IReadOnlyCollection<PluginAbstractions.PluginConfigField> schema,
        IReadOnlyDictionary<string, string>? config)
    {
        if (config is null)
        {
            return;
        }

        var invalid = schema
            .Where(f => f.Type == PluginAbstractions.PluginConfigFieldType.Integer)
            .Where(f =>
                config.TryGetValue(f.Name, out var value)
                && !string.IsNullOrWhiteSpace(value)
                && !long.TryParse(value.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _))
            .Select(f => f.Name)
            .ToArray();

        if (invalid.Length > 0)
        {
            throw new PluginConfigFieldInvalidException(invalid);
        }
    }

    private const int MaxConfigFieldValueLength = 65536;

    private static void EnforceTextFieldValueConstraints(
        IReadOnlyCollection<PluginAbstractions.PluginConfigField> schema,
        IReadOnlyDictionary<string, string>? config)
    {
        if (config is null)
        {
            return;
        }

        var invalid = schema
            .Where(f => f.Type is PluginAbstractions.PluginConfigFieldType.Text
                              or PluginAbstractions.PluginConfigFieldType.Password
                              or PluginAbstractions.PluginConfigFieldType.LargeText
                              or PluginAbstractions.PluginConfigFieldType.Select)
            .Where(f =>
                config.TryGetValue(f.Name, out var value)
                && !string.IsNullOrEmpty(value)
                && (value.Length > MaxConfigFieldValueLength || value.Contains('\0')))
            .Select(f => f.Name)
            .ToArray();

        if (invalid.Length > 0)
        {
            throw new PluginConfigFieldInvalidException(invalid);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Workload teardown for plugin instance {InstanceId} not confirmed (attempt {Attempt}); retrying.")]
    private static partial void LogWorkloadTeardownNotConfirmed(ILogger logger, Exception exception, Guid instanceId, int attempt);
}
