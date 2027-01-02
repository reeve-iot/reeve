using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Integrations;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Sessions;
using Reeve.MatterBridge.Protocol;
using Reeve.PluginAbstractions.Devices;

namespace Reeve.Infrastructure.Integrations;

public sealed partial class MatterBridgeIntegrationService(
    ReeveDbContext dbContext,
    IntegrationSettingsStore settingsStore,
    IAuthorizationService authorizationService,
    ISystemClock systemClock,
    IMatterBridgeIntegrationHost integrationHost,
    IDeviceExposureMetadataStore exposureMetadataStore,
    IWorkloadSessionRegistry sessions,
    IApplicationWorkloadLocator workloads,
    MatterBridgeLinkRequestHandler linkActions,
    IReplicaRequests replicaRequests,
    IDeploymentCapabilities deploymentCapabilities,
    IUserReferences userReferences,
    ILogger<MatterBridgeIntegrationService> logger,
    IConfigView<DeviceState> deviceState,
    IConfigView<MatterBridgeState> bridgeState,
    ICurrentUserAccessor currentUser) : IMatterBridgeIntegrationService
{
    private static readonly TimeSpan HolderAnswerTime = TimeSpan.FromSeconds(10);

    internal const string SecurityConsequenceText =
        "The Matter bridge acts as one fixed household identity. Every controller (Apple Home, Google Home, " +
        "Alexa, Home Assistant) that commissions this bridge can see and control EVERY device that is both " +
        "exposed and visible to the selected bridge identity — Matter carries no per-user signal, so there is " +
        "no per-fabric separation. To isolate devices, run a second bridge instance with its own identity.";

    private const string ExposedKey = DeviceExposureMetadataKeys.ExposedKey;

    private const string ExportedNameKey = MatterBridgeWellKnownIds.ExportedNameKey;
    private const string OnOffKindKey = MatterBridgeWellKnownIds.OnOffKindKey;

    public async Task<MatterBridgeStatusResponse> GetStatusAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        var access = await authorizationService.EnsureMayViewIntegrationsAsync(actorUserId, cancellationToken);

        var options = await LoadOptionsAsync(cancellationToken);
        var status = await BuildStatusAsync(options, cancellationToken);
        return access == IntegrationAccess.Manage ? status : ShownToViewer(status);
    }

    public async Task<MatterBridgeStatusResponse> UpdateConfigAsync(Guid actorUserId, UpdateMatterBridgeConfigRequest request, CancellationToken cancellationToken = default)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.MatterPairing, CapabilityCaller.Actor, "Changing the Matter bridge configuration is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var existing = await LoadOptionsAsync(cancellationToken);

        var instanceId = Normalize(request.InstanceId) ?? existing.InstanceId;

        var bridgeIdentityId = request.BridgeIdentityId ?? existing.BridgeIdentityId;
        if (request.Enabled && bridgeIdentityId is null)
        {
            bridgeIdentityId = await ResolveDefaultBridgeIdentityAsync(cancellationToken);
            if (bridgeIdentityId is null)
            {
                throw new IntegrationConfigurationException("A bridge identity is required to enable the Matter bridge.");
            }
        }

        var options = existing with
        {
            Enabled = request.Enabled,
            InstanceId = instanceId,
            BridgeIdentityId = bridgeIdentityId,
            ExposeCoordinators = request.ExposeCoordinators,
        };

        if (bridgeIdentityId is { } identityId && (options.Enabled || request.BridgeIdentityId is not null))
        {
            await SaveForIdentityAsync(options, identityId, cancellationToken);
        }
        else
        {
            await SaveOptionsAsync(options, cancellationToken);
        }

        await UpdateStatusAsync(
            request.Enabled ? IntegrationHealthStatus.ConfiguredNotChecked : IntegrationHealthStatus.NotConfigured,
            request.Enabled ? null : "Not configured",
            "Matter bridge configuration saved.",
            actorUserId,
            "integrations.matter-bridge.updated",
            new { request.Enabled, HasIdentity = bridgeIdentityId is not null, options.InstanceId },
            cancellationToken);

        return await BuildStatusAsync(options, cancellationToken);
    }

    public async Task<MatterBridgeIdentityResponse> GetIdentityAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var options = await LoadOptionsAsync(cancellationToken);
        var candidates = await LoadCandidatesAsync(cancellationToken);
        var defaultId = await ResolveDefaultBridgeIdentityAsync(cancellationToken) ?? Guid.Empty;

        return new MatterBridgeIdentityResponse(
            SelectedBridgeIdentityId: options.BridgeIdentityId,
            DefaultBridgeIdentityId: defaultId,
            SecurityConsequence: SecurityConsequenceText,
            Candidates: candidates);
    }

    public async Task<MatterBridgeIdentityResponse> UpdateIdentityAsync(Guid actorUserId, UpdateMatterBridgeIdentityRequest request, CancellationToken cancellationToken = default)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.MatterPairing, CapabilityCaller.Actor, "Changing the Matter bridge identity is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var existing = await LoadOptionsAsync(cancellationToken);
        var options = existing with { BridgeIdentityId = request.BridgeIdentityId };
        await SaveForIdentityAsync(options, request.BridgeIdentityId, cancellationToken);

        await UpdateAuditOnlyAsync(
            actorUserId,
            "integrations.matter-bridge.identity-updated",
            new { BridgeIdentityId = request.BridgeIdentityId },
            cancellationToken);

        return await GetIdentityAsync(actorUserId, cancellationToken);
    }

    public async Task<MatterBridgeDevicesResponse> GetDevicesAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        var access = await authorizationService.EnsureMayViewIntegrationsAsync(actorUserId, cancellationToken);

        var options = bridgeState.Current.Options;
        var bridgeIdentityId = options.BridgeIdentityId ?? await ResolveDefaultBridgeIdentityAsync(cancellationToken);
        if (bridgeIdentityId is null)
        {
            return new MatterBridgeDevicesResponse(options.ExposeCoordinators, []);
        }

        var visible = await BridgedDevicesAsync(bridgeIdentityId.Value,
            access == IntegrationAccess.Manage ? null : actorUserId, cancellationToken);
        var exposureByDevice = await LoadExposureFlagsAsync(cancellationToken);

        var devices = new List<MatterBridgeExposableDevice>();
        foreach (var device in visible)
        {
            if (!Enum.TryParse<DeviceType>(device.DeviceType, ignoreCase: false, out var type))
            {
                continue;
            }
            if (type == DeviceType.Unknown)
            {
                continue;
            }

            exposureByDevice.TryGetValue(device.Id, out var exposure);
            var effective = MatterBridgeProjection.DescribeOnOffKind(type,
                (Reeve.Contracts.Devices.BasicTilePresentation?)device.BasicTilePreferences?.PresentsAs,
                exposure?.AppliedAutoOnOffKind, exposure?.OnOffKind);
            devices.Add(new MatterBridgeExposableDevice(
                LogicalDeviceId: device.Id,
                FriendlyName: device.FriendlyName,
                DeviceType: device.DeviceType,
                RoomName: device.RoomName,
                IsExposed: exposure?.IsExposed ?? false,
                IsCoordinator: type == DeviceType.Coordinator,
                ExportedName: exposure?.ExportedName,
                OnOffKind: exposure?.OnOffKind)
            {
                AutoOnOffKind = effective?.Auto,
                AutoFollowsShowsAs = effective?.AutoFollowsShowsAs ?? false,
                PendingAutoOnOffKind = effective?.PendingAuto,
            });
        }

        return new MatterBridgeDevicesResponse(options.ExposeCoordinators, devices);
    }

    public async Task<MatterBridgeExposableDevice> SetDeviceExposureAsync(Guid actorUserId, Guid logicalDeviceId, UpdateMatterBridgeDeviceExposureRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var device = await dbContext.LogicalDevices
            .Include(d => d.Room)
            .Include(d => d.Sources)
            .FirstOrDefaultAsync(d => d.Id == logicalDeviceId, cancellationToken)
            ?? throw new Reeve.Application.Devices.LogicalDeviceNotFoundException(logicalDeviceId);

        var metadata = await SetExposedFlagAsync(device, request.IsExposed, cancellationToken);

        await UpdateAuditOnlyAsync(
            actorUserId,
            "integrations.matter-bridge.device-exposure-updated",
            new { LogicalDeviceId = logicalDeviceId, request.IsExposed },
            cancellationToken);

        return Project(device, request.IsExposed, ReadExportedName(metadata), MatterBridgeProjection.ReadOnOffKind(metadata), MatterBridgeProjection.ReadAppliedAutoKind(metadata));
    }

    public async Task<MatterBridgeExposableDevice> SetDeviceNameAsync(Guid actorUserId, Guid logicalDeviceId, UpdateMatterBridgeDeviceNameRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var device = await dbContext.LogicalDevices
            .Include(d => d.Room)
            .Include(d => d.Sources)
            .FirstOrDefaultAsync(d => d.Id == logicalDeviceId, cancellationToken)
            ?? throw new Reeve.Application.Devices.LogicalDeviceNotFoundException(logicalDeviceId);

        var name = string.IsNullOrWhiteSpace(request.ExportedName) ? null : request.ExportedName.Trim();
        var metadata = await SetExportedNameAsync(device, name, cancellationToken);

        await UpdateAuditOnlyAsync(
            actorUserId,
            "integrations.matter-bridge.device-name-updated",
            new { LogicalDeviceId = logicalDeviceId, ExportedName = name },
            cancellationToken);

        return Project(device, ReadExposed(metadata), ReadExportedName(metadata), MatterBridgeProjection.ReadOnOffKind(metadata), MatterBridgeProjection.ReadAppliedAutoKind(metadata));
    }

    public async Task<MatterBridgeExposableDevice> SetDeviceOnOffKindAsync(Guid actorUserId, Guid logicalDeviceId, UpdateMatterBridgeDeviceOnOffKindRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var device = await dbContext.LogicalDevices
            .Include(d => d.Room)
            .Include(d => d.Sources)
            .FirstOrDefaultAsync(d => d.Id == logicalDeviceId, cancellationToken)
            ?? throw new Reeve.Application.Devices.LogicalDeviceNotFoundException(logicalDeviceId);

        if (!Enum.TryParse<DeviceType>(device.DeviceType, ignoreCase: false, out var type) || !MatterBridgeProjection.SupportsOnOffKind(type))
        {
            throw new IntegrationConfigurationException("Only a Switch or an Outlet can be exported as a light, a plug or a wall switch.");
        }

        string? kind = null;
        if (!string.IsNullOrWhiteSpace(request.OnOffKind))
        {
            kind = MatterBridgeProjection.NormalizeOnOffKind(request.OnOffKind)
                ?? throw new IntegrationConfigurationException("The export type must be 'light', 'plug' or 'switch'.");
        }
        else
        {
            await SetAppliedAutoKindAsync(device, MatterBridgeProjection.KindFromShowsAs(type, ShowsAsOf(device)), cancellationToken);
        }
        var metadata = await SetOnOffKindAsync(device, kind, cancellationToken);

        await UpdateAuditOnlyAsync(
            actorUserId,
            "integrations.matter-bridge.device-on-off-kind-updated",
            new { LogicalDeviceId = logicalDeviceId, OnOffKind = kind },
            cancellationToken);

        return Project(device, ReadExposed(metadata), ReadExportedName(metadata), MatterBridgeProjection.ReadOnOffKind(metadata), MatterBridgeProjection.ReadAppliedAutoKind(metadata));
    }

    private static Reeve.Contracts.Devices.BasicTilePresentation? ShowsAsOf(LogicalDevice device) =>
        (Reeve.Contracts.Devices.BasicTilePresentation?)device.BasicTilePreferences?.PresentsAs;

    private static MatterBridgeExposableDevice Project(LogicalDevice device, bool isExposed, string? exportedName, string? onOffKind, string? appliedAutoKind)
    {
        var typeName = string.IsNullOrWhiteSpace(device.DeviceType) ? nameof(DeviceType.Unknown) : device.DeviceType;
        var effective = Enum.TryParse<DeviceType>(typeName, ignoreCase: false, out var type)
            ? MatterBridgeProjection.DescribeOnOffKind(type, ShowsAsOf(device), appliedAutoKind, onOffKind)
            : null;
        return new MatterBridgeExposableDevice(
            LogicalDeviceId: device.Id,
            FriendlyName: device.FriendlyName,
            DeviceType: typeName,
            RoomName: device.Room?.Name,
            IsExposed: isExposed,
            IsCoordinator: string.Equals(typeName, nameof(DeviceType.Coordinator), StringComparison.Ordinal),
            ExportedName: exportedName,
            OnOffKind: onOffKind)
        {
            AutoOnOffKind = effective?.Auto,
            AutoFollowsShowsAs = effective?.AutoFollowsShowsAs ?? false,
            PendingAutoOnOffKind = effective?.PendingAuto,
        };
    }

    public async Task ResyncExposureAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        await ApplyShowsAsToAutoDevicesAsync(actorUserId, cancellationToken);

        await RunLinkActionAsync(new MatterBridgeLinkRequest(MatterBridgeLinkVerb.Rebuild), cancellationToken);
    }

    private async Task ApplyShowsAsToAutoDevicesAsync(Guid actorUserId, CancellationToken cancellationToken)
    {
        var exposureByDevice = await LoadExposureFlagsAsync(cancellationToken);
        var candidates = await dbContext.LogicalDevices
            .AsNoTracking()
            .Include(d => d.Sources)
            .Where(d => d.DeviceType == nameof(DeviceType.Switch) || d.DeviceType == nameof(DeviceType.Outlet))
            .ToListAsync(cancellationToken);

        var changed = new List<Guid>();
        foreach (var device in candidates)
        {
            exposureByDevice.TryGetValue(device.Id, out var exposure);
            if (exposure?.OnOffKind is not null || !Enum.TryParse<DeviceType>(device.DeviceType, ignoreCase: false, out var type))
            {
                continue;
            }
            var wanted = MatterBridgeProjection.KindFromShowsAs(type, ShowsAsOf(device));
            if (wanted == exposure?.AppliedAutoOnOffKind)
            {
                continue;
            }
            try
            {
                await SetAppliedAutoKindAsync(device, wanted, cancellationToken);
                changed.Add(device.Id);
            }
            catch (IntegrationConfigurationException ex)
            {
                logger.LogWarning(ex, "Could not store the Auto kind of device {DeviceId}; it keeps its current Matter type.", device.Id);
            }
        }

        if (changed.Count > 0)
        {
            await UpdateAuditOnlyAsync(actorUserId, "integrations.matter-bridge.auto-kinds-applied", new { DeviceIds = changed }, cancellationToken);
        }
    }

    public async Task<MatterBridgeCommissioningStateResponse?> OpenCommissioningWindowAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.MatterPairing, CapabilityCaller.Actor, "Opening a Matter commissioning window is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        MatterBridgeCommissioningState? fresh;
        try
        {
            fresh = await RunLinkActionAsync(new MatterBridgeLinkRequest(MatterBridgeLinkVerb.OpenWindow), cancellationToken);
        }
        catch (MatterBridgeCommandUnconfirmedException)
        {
            await AuditUnconfirmedAsync(actorUserId, "integrations.matter-bridge.window-opened", cancellationToken);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await AuditUnconfirmedAsync(actorUserId, "integrations.matter-bridge.window-opened", CancellationToken.None);
            throw;
        }

        await UpdateAuditOnlyAsync(actorUserId, "integrations.matter-bridge.window-opened", new { }, cancellationToken);

        return ToCommissioningResponse(fresh);
    }

    public async Task RemoveFabricAsync(Guid actorUserId, int fabricIndex, CancellationToken cancellationToken = default)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.MatterPairing, CapabilityCaller.Actor, "Removing a Matter fabric is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        try
        {
            await RunLinkActionAsync(new MatterBridgeLinkRequest(MatterBridgeLinkVerb.RemoveFabric, fabricIndex), cancellationToken);
        }
        catch (MatterBridgeCommandUnconfirmedException)
        {
            await UpdateAuditOnlyAsync(
                actorUserId,
                "integrations.matter-bridge.fabric-removed",
                new { FabricIndex = fabricIndex, Confirmed = false },
                cancellationToken);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await UpdateAuditOnlyAsync(
                actorUserId,
                "integrations.matter-bridge.fabric-removed",
                new { FabricIndex = fabricIndex, Confirmed = false },
                CancellationToken.None);
            throw;
        }

        await UpdateAuditOnlyAsync(actorUserId, "integrations.matter-bridge.fabric-removed", new { FabricIndex = fabricIndex }, cancellationToken);
    }

    public async Task<MatterBridgeCommissioningStateResponse?> RotatePairingCodeAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        deploymentCapabilities.Ensure(CapabilitySwitches.MatterPairing, CapabilityCaller.Actor, "Rotating the Matter pairing code is refused.");
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        MatterBridgeCommissioningState? fresh;
        try
        {
            fresh = await RunLinkActionAsync(new MatterBridgeLinkRequest(MatterBridgeLinkVerb.RotateCode), cancellationToken);
        }
        catch (MatterBridgeCommandUnconfirmedException)
        {
            await AuditUnconfirmedAsync(actorUserId, "integrations.matter-bridge.code-rotated", cancellationToken);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await AuditUnconfirmedAsync(actorUserId, "integrations.matter-bridge.code-rotated", CancellationToken.None);
            throw;
        }

        await UpdateAuditOnlyAsync(actorUserId, "integrations.matter-bridge.code-rotated", new { }, cancellationToken);

        return ToCommissioningResponse(fresh);
    }

    public async Task<MatterBridgeScenesResponse> GetScenesAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        var access = await authorizationService.EnsureMayViewIntegrationsAsync(actorUserId, cancellationToken);
        var shown = access == IntegrationAccess.Manage
            ? dbContext.Scenes
            : dbContext.Scenes.Where(await authorizationService.GetAccessibleScenesFilterAsync(actorUserId, cancellationToken));

        var scenes = await shown
            .AsNoTracking()
            .OrderBy(scene => scene.Name)
            .ToListAsync(cancellationToken);

        var exposureByScene = await LoadSceneExposureFlagsAsync(cancellationToken);

        var sceneList = new List<MatterBridgeExposableScene>();
        foreach (var scene in scenes)
        {
            exposureByScene.TryGetValue(scene.Id, out var isExposed);
            sceneList.Add(new MatterBridgeExposableScene(
                SceneId: scene.Id,
                Name: scene.Name,
                IsEnabled: scene.IsEnabled,
                IsExposed: isExposed));
        }

        return new MatterBridgeScenesResponse(sceneList);
    }

    public async Task<MatterBridgeExposableScene> SetSceneExposureAsync(Guid actorUserId, Guid sceneId, UpdateMatterBridgeSceneExposureRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.IntegrationsManage, cancellationToken);

        var scene = await dbContext.Scenes
            .FirstOrDefaultAsync(s => s.Id == sceneId, cancellationToken)
            ?? throw new Reeve.Application.Scenes.SceneNotFoundException(sceneId);

        await SceneBridgeExposureStore.UpsertAsync(dbContext, sceneId, request.IsExposed, cancellationToken);

        await UpdateAuditOnlyAsync(
            actorUserId,
            "integrations.matter-bridge.scene-exposure-updated",
            new { SceneId = sceneId, request.IsExposed },
            cancellationToken);

        return new MatterBridgeExposableScene(
            SceneId: scene.Id,
            Name: scene.Name,
            IsEnabled: scene.IsEnabled,
            IsExposed: request.IsExposed);
    }

    private async Task<IReadOnlyList<DeviceRecord>> BridgedDevicesAsync(
        Guid bridgeIdentityId, Guid? viewerId, CancellationToken cancellationToken)
    {
        var query = dbContext.LogicalDevices.AsNoTracking()
            .Where(await authorizationService.GetAccessibleDevicesFilterAsync(bridgeIdentityId, cancellationToken));
        if (viewerId is { } viewer)
        {
            query = query.Where(await authorizationService.GetAccessibleDevicesFilterAsync(viewer, cancellationToken));
        }

        var ordered = await query.OrderBy(device => device.FriendlyName).ThenBy(device => device.Id)
            .Select(device => device.Id)
            .ToListAsync(cancellationToken);
        var allowed = currentUser.Principal is { } principal
            ? await authorizationService.FilterDevicesWithinPatScopeAsync(principal, ordered, cancellationToken)
            : ordered.ToHashSet();
        var devices = deviceState.Current.Devices;
        return [.. ordered.Where(id => allowed.Contains(id) && devices.ContainsKey(id)).Select(id => devices[id])];
    }

    private static MatterBridgeStatusResponse ShownToViewer(MatterBridgeStatusResponse status) => status with
    {
        HealthMessage = null,
        Commissioning = status.Commissioning is { } commissioning
            ? commissioning with { QrCodePayload = null, ManualPairingCode = null }
            : null,
        Fabrics = [.. status.Fabrics.Select(fabric => fabric with { Label = null })],
        Preflight = [.. status.Preflight.Select(item => item with { Detail = null })],
    };

    private async Task<MatterBridgeOptions> LoadOptionsAsync(CancellationToken cancellationToken)
    {
        var stored = await settingsStore.GetValueAsync<MatterBridgeOptions>(
            MatterBridgeWellKnownIds.SettingsKey, MatterBridgeOptions.ConfigSettingKey, cancellationToken);
        return stored ?? new MatterBridgeOptions();
    }

    private Task SaveOptionsAsync(MatterBridgeOptions options, CancellationToken cancellationToken) =>
        settingsStore.SaveValueAsync(MatterBridgeWellKnownIds.SettingsKey, MatterBridgeOptions.ConfigSettingKey, options, systemClock.UtcNow, cancellationToken);

    private async Task SaveForIdentityAsync(MatterBridgeOptions options, Guid identityId, CancellationToken cancellationToken)
    {
        if (!await userReferences.WriteWhileUserExistsAsync(identityId, token => SaveOptionsAsync(options, token), cancellationToken))
        {
            throw new IntegrationConfigurationException("The selected bridge identity is not a known user.");
        }
    }

    private async Task<MatterBridgeCommissioningState?> RunLinkActionAsync(MatterBridgeLinkRequest request, CancellationToken cancellationToken)
    {
        var answer = await LocateBridgeAsync(cancellationToken) switch
        {
            AdapterSessionLocation.Here => await linkActions.HandleAsync(request, cancellationToken),
            AdapterSessionLocation.At holder => await AskHolderAsync(holder.ReplicaId, request, cancellationToken),
            AdapterSessionLocation.NotKnownYet => throw new MatterBridgeLinkBusyException(
                "This replica does not know yet which replica the Matter bridge is connected to. Nothing ran; retry in a moment."),
            _ => throw NotConnected(),
        };

        return answer.Result switch
        {
            MatterBridgeLinkResult.Confirmed => answer.State,
            MatterBridgeLinkResult.NotConnected => throw NotConnected(),
            _ => throw new MatterBridgeCommandUnconfirmedException(
                "The Matter bridge did not confirm the action in time; it may still have applied it."),
        };
    }

    private async Task<MatterBridgeLinkAnswer> AskHolderAsync(
        string replicaId, MatterBridgeLinkRequest request, CancellationToken cancellationToken) =>
        await replicaRequests.AskAsync<MatterBridgeLinkRequest, MatterBridgeLinkAnswer>(
            replicaId, request, HolderAnswerTime, cancellationToken) switch
        {
            ReplicaAnswer<MatterBridgeLinkAnswer>.Answered answered => answered.Value,
            ReplicaAnswer<MatterBridgeLinkAnswer>.Gone => throw new IntegrationConfigurationException(
                $"The Matter bridge is not connected: backend replica '{replicaId}', which held its connection, has stopped. The bridge reconnects by itself; retry in a moment."),
            _ => throw new MatterBridgeCommandUnconfirmedException(
                $"Backend replica '{replicaId}', which holds the Matter bridge's connection, did not answer in time, so the action is not confirmed; it may still have been applied."),
        };

    private async Task<AdapterSessionLocation> LocateBridgeAsync(CancellationToken cancellationToken) =>
        await workloads.FindAsync(MatterBridgeWellKnownIds.ApplicationTypeId, MatterBridgeWellKnownIds.WorkloadId, cancellationToken) is { } bridge
            ? await sessions.LocateAsync(bridge, cancellationToken)
            : new AdapterSessionLocation.Nowhere();

    private Task AuditUnconfirmedAsync(Guid actorUserId, string eventType, CancellationToken cancellationToken) =>
        UpdateAuditOnlyAsync(actorUserId, eventType, new { Confirmed = false }, cancellationToken);

    private static IntegrationConfigurationException NotConnected() =>
        new("The Matter bridge is not connected. Enable it and ensure the sidecar is running, then retry.");

    private async Task<MatterBridgeStatusResponse> BuildStatusAsync(MatterBridgeOptions options, CancellationToken cancellationToken)
    {
        var status = await dbContext.IntegrationStatuses
            .AsNoTracking()
            .SingleOrDefaultAsync(s => s.Kind == IntegrationKind.MatterBridge, cancellationToken);

        var liveCommissioning = integrationHost.LastCommissioningState;
        var liveFabrics = integrationHost.LastFabricList;
        var commissioning = ToCommissioningResponse(
            liveCommissioning ?? await LoadCachedProjectionAsync<MatterBridgeCommissioningState>(
                MatterBridgeWellKnownIds.CommissioningProjectionKey, cancellationToken));
        var fabrics = ToFabricResponses(
            liveFabrics ?? await LoadCachedProjectionAsync<MatterBridgeFabricList>(
                MatterBridgeWellKnownIds.FabricListProjectionKey, cancellationToken));

        var healthStatus = status?.HealthStatus ?? IntegrationHealthStatus.NotConfigured;
        var identityIsExplicit = options.BridgeIdentityId is not null;
        var hasEffectiveIdentity = identityIsExplicit
            || await ResolveDefaultBridgeIdentityAsync(cancellationToken) is not null;

        var location = await LocateBridgeAsync(cancellationToken);

        return new MatterBridgeStatusResponse(
            Config: MapConfig(options),
            HealthStatus: healthStatus.ToString(),
            HealthMessage: status?.Message,
            LastSuccessfulCheckAtUtc: status?.LastSuccessfulCheckAtUtc,
            Commissioning: commissioning,
            Fabrics: fabrics,
            Preflight: BuildPreflight(options, hasEffectiveIdentity, identityIsExplicit, location, integrationHost.LinkRunning));
    }

    private async Task<TValue?> LoadCachedProjectionAsync<TValue>(string settingKey, CancellationToken cancellationToken)
        where TValue : class
    {
        try
        {
            return await settingsStore.GetValueAsync<TValue>(MatterBridgeWellKnownIds.SettingsKey, settingKey, cancellationToken);
        }
        catch (Exception ex)
        {
            LogProjectionReadFailed(logger, ex, settingKey);
            return null;
        }
    }

    private static MatterBridgeConfigResponse MapConfig(MatterBridgeOptions options) => new(
        Enabled: options.Enabled,
        InstanceId: options.InstanceId,
        BridgeIdentityId: options.BridgeIdentityId,
        ExposeCoordinators: options.ExposeCoordinators);

    private static MatterBridgeCommissioningStateResponse? ToCommissioningResponse(MatterBridgeCommissioningState? state)
    {
        if (state is null)
        {
            return null;
        }
        var windowOpen = state.WindowOpen;
        return new MatterBridgeCommissioningStateResponse(
            Commissioned: state.Commissioned,
            WindowOpen: windowOpen,
            VendorId: state.VendorId,
            ProductId: state.ProductId,
            WindowKind: windowOpen ? state.WindowKind : null,
            QrCodePayload: windowOpen ? state.QrCodePayload : null,
            ManualPairingCode: windowOpen ? state.ManualPairingCode : null,
            WindowExpiresAtUtc: windowOpen ? state.WindowExpiresAtUtc : null);
    }

    private static List<MatterBridgeFabricResponse> ToFabricResponses(MatterBridgeFabricList? list)
    {
        if (list is null || list.Fabrics.Count == 0)
        {
            return [];
        }
        return list.Fabrics
            .Select(f => new MatterBridgeFabricResponse(
                FabricIndex: f.FabricIndex,
                RootVendorId: f.RootVendorId,
                EcosystemName: EcosystemNameForVendor(f.RootVendorId),
                NodeId: f.NodeId,
                Label: f.Label))
            .ToList();
    }

    internal static string? EcosystemNameForVendor(int rootVendorId) => rootVendorId switch
    {
        0x1349 => "Apple Home",
        0x100B => "Google Home",
        0x1217 => "Amazon Alexa",
        0x1049 => "Samsung SmartThings",
        0x125F => "Home Assistant",
        _ => null,
    };

    private const string CategoryCheck = "check";
    private const string CategoryDeployment = "deployment";

    private static List<MatterBridgePreflightItem> BuildPreflight(
        MatterBridgeOptions options, bool hasEffectiveIdentity, bool identityIsExplicit,
        AdapterSessionLocation location, bool linkRunsHere)
    {
        var items = new List<MatterBridgePreflightItem>();

        items.Add(new MatterBridgePreflightItem(
            Key: "bridge-identity",
            Title: "The bridge has an identity to act as",
            Status: hasEffectiveIdentity ? "pass" : "fail",
            Detail: !hasEffectiveIdentity
                ? "No user exists for the bridge to act as. Create a user first."
                : identityIsExplicit
                    ? "Acting as the selected household identity."
                    : "Acting as the default identity (the primary admin). Pick a specific identity on the Setup screen to narrow what the bridge exposes.",
            Category: CategoryCheck));

        var (linkStatus, linkDetail) = (options.Enabled, location) switch
        {
            (false, _) => ("manual", "Enable the bridge to activate the link."),
            (_, AdapterSessionLocation.Here) when linkRunsHere => ("pass", (string?)null),
            (_, AdapterSessionLocation.Here) => ("fail",
                "The bridge is connected, but its link did not start. Check that the bridge has an identity to act as and read this replica's log."),
            (_, AdapterSessionLocation.At holder) => ("pass",
                $"Active on backend replica '{holder.ReplicaId}', the one the bridge is connected to."),
            (_, AdapterSessionLocation.NotKnownYet) => ("manual",
                "This replica does not know yet which replica the bridge is connected to. This is not a failure; look again in a moment."),
            _ => ("fail", "The bridge is not connected to any backend replica. Check that its container is running and reaches the backend."),
        };

        items.Add(new MatterBridgePreflightItem(
            Key: "link-owner",
            Title: "The bridge link is active on a backend replica",
            Status: linkStatus,
            Detail: linkDetail,
            Category: CategoryCheck));

        items.Add(Deployment("ipv6", "IPv6 is reachable on the bridge host's LAN",
            "The bridge sidecar checks this on the host it runs on (not the backend) and refuses to start without it. Matter needs IPv6 for mDNS/DNS-SD."));

        items.Add(Deployment("lan-reachable-host", "The bridge runs on one host that shares the LAN with your controllers",
            "The bridge must run on a single host on the same LAN/L2 segment as your controllers (IPv6 + mDNS). Reeve deploys it as one workload: with the Docker provider on the backend's Docker host, on Kubernetes on the node the scheduler picks, so that node must reach the LAN, or set the bridge's network mode to operatorNetwork and pick the network in its lanNetwork parameter; with the Manual provider it runs wherever you start it."));
        items.Add(Deployment("network-interface", "Multi-NIC hosts pin the LAN advertise interface",
            "If the bridge host has more than one NIC, set the bridge's networkInterface parameter to the LAN NIC name, or to an address that host holds, so mDNS advertises on the right one. The bridge refuses to start if the value matches no interface."));
        items.Add(Deployment("l2-segment", "The bridge shares an L2 segment with every controller hub",
            "Apple TV/HomePod, Nest, Echo and Home Assistant must reach the bridge over the same LAN segment — Matter discovery is local mDNS, not routed."));
        items.Add(Deployment("firewall", "The host firewall allows inbound UDP 5540 + 5353 from the LAN",
            "Open these in the host firewall (firewalld/ufw/nftables). On Kubernetes, hostNetwork pods bypass NetworkPolicy, so the node firewall is what matters. Never expose 5540 to the WAN."));
        items.Add(Deployment("mdns-reflector", "Cross-VLAN controllers have an mDNS reflector + UDP 5540 allowed across",
            "Only needed if controllers live on a different VLAN/subnet from the bridge."));
        items.Add(Deployment("ap-isolation", "Wi-Fi client/AP isolation is OFF for the bridge host and controllers",
            "Or use wired connections for the bridge host."));
        items.Add(Deployment("fabric-backup", "Fabric-state persistence is configured AND backed up",
            "Losing the fabric blob forces re-commissioning of every ecosystem — verify the volume snapshot / DB DR export."));

        return items;
    }

    private static MatterBridgePreflightItem Deployment(string key, string title, string detail) =>
        new(key, title, "manual", detail, CategoryDeployment);

    private async Task<IReadOnlyList<MatterBridgeIdentityCandidate>> LoadCandidatesAsync(CancellationToken cancellationToken)
    {
        var users = await dbContext.Users
            .AsNoTracking()
            .Where(u => u.Status == UserStatus.Active)
            .OrderByDescending(u => u.IsBuiltInAdministrator)
            .ThenBy(u => u.DisplayName)
            .Select(u => new MatterBridgeIdentityCandidate(u.Id, u.UserName, u.DisplayName, u.IsBuiltInAdministrator))
            .ToListAsync(cancellationToken);
        return users;
    }

    private async Task<Guid?> ResolveDefaultBridgeIdentityAsync(CancellationToken cancellationToken)
    {
        var builtIn = await dbContext.Users
            .AsNoTracking()
            .Where(u => u.IsBuiltInAdministrator && u.Status == UserStatus.Active)
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (builtIn is not null)
        {
            return builtIn;
        }

        return await dbContext.Users
            .AsNoTracking()
            .Where(u => u.Status == UserStatus.Active)
            .OrderBy(u => u.Id)
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private sealed record DeviceExposureMetadata(bool IsExposed, string? ExportedName, string? OnOffKind, string? AppliedAutoOnOffKind);

    private async Task<IReadOnlyDictionary<Guid, DeviceExposureMetadata>> LoadExposureFlagsAsync(CancellationToken cancellationToken)
    {
        var rows = await dbContext.DeviceCloudExposures
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var result = new Dictionary<Guid, DeviceExposureMetadata>();
        foreach (var row in rows)
        {
            result[row.LogicalDeviceId] = new DeviceExposureMetadata(ReadExposed(row.MetadataJson), ReadExportedName(row.MetadataJson), MatterBridgeProjection.ReadOnOffKind(row.MetadataJson), MatterBridgeProjection.ReadAppliedAutoKind(row.MetadataJson));
        }
        return result;
    }

    private async Task<Dictionary<Guid, bool>> LoadSceneExposureFlagsAsync(CancellationToken cancellationToken)
    {
        var rows = await dbContext.SceneBridgeExposures
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var result = new Dictionary<Guid, bool>();
        foreach (var row in rows)
        {
            result[row.SceneId] = row.IsExposed;
        }
        return result;
    }

    internal static bool ReadExposed(JsonDocument? metadata) =>
        metadata is not null
        && metadata.RootElement.ValueKind == JsonValueKind.Object
        && metadata.RootElement.TryGetProperty(ExposedKey, out var v)
        && v.ValueKind == JsonValueKind.True;

    private static string? ReadExportedName(JsonDocument? metadata)
    {
        if (metadata is null
            || metadata.RootElement.ValueKind != JsonValueKind.Object
            || !metadata.RootElement.TryGetProperty(ExportedNameKey, out var v)
            || v.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        var name = v.GetString();
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private Task<JsonDocument> SetOnOffKindAsync(LogicalDevice device, string? onOffKind, CancellationToken cancellationToken) =>
        MutateExposureMetadataAsync(
            device,
            OnOffKindKey,
            onOffKind is null ? null : JsonSerializer.Serialize(onOffKind),
            cancellationToken);

    private Task<JsonDocument> SetAppliedAutoKindAsync(LogicalDevice device, string? kind, CancellationToken cancellationToken) =>
        MutateExposureMetadataAsync(
            device,
            MatterBridgeWellKnownIds.AppliedAutoOnOffKindKey,
            kind is null ? null : JsonSerializer.Serialize(kind),
            cancellationToken);

    private Task<JsonDocument> SetExposedFlagAsync(LogicalDevice device, bool isExposed, CancellationToken cancellationToken) =>
        MutateExposureMetadataAsync(device, ExposedKey, isExposed ? "true" : "false", cancellationToken);

    private Task<JsonDocument> SetExportedNameAsync(LogicalDevice device, string? exportedName, CancellationToken cancellationToken) =>
        MutateExposureMetadataAsync(
            device,
            ExportedNameKey,
            exportedName is null ? null : JsonSerializer.Serialize(exportedName),
            cancellationToken);

    private async Task<JsonDocument> MutateExposureMetadataAsync(
        LogicalDevice device,
        string key,
        string? valueJson,
        CancellationToken cancellationToken)
    {
        var pluginInstanceId = device.PluginInstanceId is { } owner && owner != Guid.Empty
            ? owner
            : await dbContext.DeviceCloudExposures.AsNoTracking()
                .Where(m => m.LogicalDeviceId == device.Id)
                .Select(m => (Guid?)m.PluginInstanceId)
                .FirstOrDefaultAsync(cancellationToken);
        if (pluginInstanceId is null)
        {
            throw new IntegrationConfigurationException("The device has no owning plugin instance to attribute the exposure flag to.");
        }

        return await exposureMetadataStore.SetKeyAsync(device.Id, pluginInstanceId.Value, key, valueJson, systemClock.UtcNow, cancellationToken);
    }

    private async Task UpdateStatusAsync(IntegrationHealthStatus healthStatus, string? healthMessage, string auditDescription, Guid actorUserId, string eventType, object metadata, CancellationToken cancellationToken)
    {
        var now = systemClock.UtcNow;
        var status = await dbContext.IntegrationStatuses.SingleOrDefaultAsync(entity => entity.Kind == IntegrationKind.MatterBridge, cancellationToken);
        if (status is not null)
        {
            status.Update(healthStatus, null, healthMessage);
        }
        dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), actorUserId, eventType, "integrations", auditDescription, JsonSerializer.Serialize(metadata), now));
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task UpdateAuditOnlyAsync(Guid actorUserId, string eventType, object metadata, CancellationToken cancellationToken)
    {
        var now = systemClock.UtcNow;
        dbContext.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), actorUserId, eventType, "integrations", eventType, JsonSerializer.Serialize(metadata), now));
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not read the cached Matter-bridge {Key} projection.")]
    private static partial void LogProjectionReadFailed(ILogger logger, Exception exception, string key);
}
