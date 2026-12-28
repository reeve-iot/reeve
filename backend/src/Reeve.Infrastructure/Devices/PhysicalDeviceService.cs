using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Devices.Grains;

namespace Reeve.Infrastructure.Devices;

public sealed class PhysicalDeviceService(
    ReeveDbContext dbContext,
    ISystemClock systemClock,
    ICurrentUserAccessor currentUserAccessor,
    IAuthorizationService authorizationService,
    DeviceAccessContextProvider accessContexts,
    IPluginInstanceManager plugins,
    SessionLossReader sessionLoss,
    ILiveDeviceStates liveStates,
    Microsoft.Extensions.Options.IOptions<AutomationFreshnessOptions>? freshnessOptions = null) : IPhysicalDeviceService
{
    private readonly AutomationFreshnessOptions freshness = freshnessOptions?.Value ?? new AutomationFreshnessOptions();

    public async Task<IReadOnlyCollection<PhysicalDeviceSummaryResponse>> GetPhysicalDevicesAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var now = systemClock.UtcNow;
        var accessContext = await accessContexts.GetAsync(userId, cancellationToken);

        IQueryable<LogicalDevice> query = dbContext.LogicalDevices
            .AsNoTracking()
            .AsSplitQuery()
            .Include(entity => entity.Sources)
                .ThenInclude(source => source.CurrentState)
            .Include(entity => entity.Room);

        if (!accessContext.BaseCanView)
        {
            var deviceIdsWithOverrides = accessContext.Overrides.Keys.ToArray();
            query = query.Where(d => deviceIdsWithOverrides.Contains(d.Id));
        }

        var unwritten = liveStates.Unwritten();
        var devices = await query.ToListAsync(cancellationToken);
        unwritten.ShowOn(devices);
        var pluginsById = await LoadPluginAttributionAsync(cancellationToken);

        var principal = currentUserAccessor.Principal;
        var scopeAllowed = principal is null
            ? null
            : await authorizationService.FilterDevicesWithinPatScopeAsync(
                principal, devices.Select(d => d.Id).ToArray(), cancellationToken);

        var visible = devices
            .Where(device => scopeAllowed is null || scopeAllowed.Contains(device.Id))
            .Select(device => new { Device = device, Access = DeviceAccessContextProvider.ResolveAccess(accessContext, device.Id, now) })
            .Where(item => item.Access.CanView)
            .ToArray();
        var lostInstances = await sessionLoss.ReadLostAsync(
            visible.SelectMany(item => item.Device.Sources).Select(source => source.PluginInstanceId), cancellationToken);

        return visible
            .SelectMany(item => item.Device.Sources
                .OrderBy(s => s.Priority)
                .Select(source => MapSummary(item.Device, source, item.Access, now, freshness, pluginsById, lostInstances)))
            .OrderBy(row => row.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public async Task<PhysicalDeviceDetailResponse> GetPhysicalDeviceAsync(Guid userId, Guid deviceSourceId, CancellationToken cancellationToken = default)
    {
        var now = systemClock.UtcNow;

        var device = await dbContext.LogicalDevices
            .AsNoTracking()
            .AsSplitQuery()
            .Include(entity => entity.Sources)
                .ThenInclude(source => source.CurrentState)
            .Include(entity => entity.Room)
            .SingleOrDefaultAsync(entity => entity.Sources.Any(s => s.Id == deviceSourceId), cancellationToken)
            ?? throw new DeviceNotFoundException(deviceSourceId);

        var accessContext = await accessContexts.GetAsync(userId, cancellationToken);
        var access = DeviceAccessContextProvider.ResolveAccess(accessContext, device.Id, now);

        if (!access.CanView) throw new DeviceNotFoundException(deviceSourceId);

        var principal = currentUserAccessor.Principal;
        if (principal is not null && !await authorizationService.IsDeviceWithinPatScopeAsync(principal, device.Id, cancellationToken))
        {
            throw new DeviceNotFoundException(deviceSourceId);
        }

        await liveStates.ShowLiveAsync(device, cancellationToken);

        var recentCommands = await dbContext.DeviceCommandLogs
            .AsNoTracking()
            .Where(entry => entry.LogicalDeviceId == device.Id && entry.DeviceSourceId == deviceSourceId)
            .OrderByDescending(entry => entry.CreatedAtUtc)
            .Take(20)
            .ToListAsync(cancellationToken);

        var source = device.Sources.First(s => s.Id == deviceSourceId);
        var pluginsById = await LoadPluginAttributionAsync(cancellationToken);
        var lostInstances = await sessionLoss.ReadLostAsync([source.PluginInstanceId], cancellationToken);

        return MapDetail(device, source, recentCommands, access, now, freshness, pluginsById, lostInstances) with
        {
            SupportsRedescribe = plugins.GetInputPlugin(source.PluginInstanceId) is { SupportsRedescribe: true },
        };
    }

    private async Task<IReadOnlyDictionary<Guid, (string TypeId, string Name)>> LoadPluginAttributionAsync(CancellationToken cancellationToken)
    {
        var rows = await dbContext.PluginInstances
            .AsNoTracking()
            .Select(instance => new { instance.Id, instance.PluginTypeId, instance.DisplayName })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(row => row.Id, row => (row.PluginTypeId, row.DisplayName));
    }

    private static (SourceHealth Health, string Freshness, DateTimeOffset LastHeardAtUtc) PresentSource(
        DeviceSource source, DateTimeOffset now, AutomationFreshnessOptions freshness, int? freshnessTtlOverride, IReadOnlySet<Guid> lostInstances)
    {
        var staleTtl = DeviceFreshnessLabel.ResolveTtl(source.DeviceType, freshness, freshnessTtlOverride);
        var lastHeardAtUtc = source.CurrentState?.LastSeenAtUtc ?? source.LastSeenAtUtc;
        var health = SourceHealthPresentation.Compute(source.Health, lastHeardAtUtc, now, staleTtl);

        var availability = health == SourceHealth.Offline ? DeviceAvailability.Offline : DeviceAvailability.Online;
        var label = DeviceFreshnessLabel.Compute(
            availability, source.CurrentState?.LastSeenAtUtc, now, staleTtl, lostInstances.Contains(source.PluginInstanceId));

        return (health, label, lastHeardAtUtc);
    }

    private static (string? TypeId, string? DisplayName) ResolvePlugin(
        DeviceSource source, IReadOnlyDictionary<Guid, (string TypeId, string Name)> pluginsById)
        => pluginsById.TryGetValue(source.PluginInstanceId, out var attribution)
            ? (attribution.TypeId, attribution.Name)
            : (null, null);

    private static PhysicalDeviceSummaryResponse MapSummary(
        LogicalDevice device,
        DeviceSource source,
        EffectiveDeviceAccessResponse access,
        DateTimeOffset now,
        AutomationFreshnessOptions freshness,
        IReadOnlyDictionary<Guid, (string TypeId, string Name)> pluginsById,
        IReadOnlySet<Guid> lostInstances)
    {
        var (health, label, lastHeardAtUtc) = PresentSource(source, now, freshness, device.FreshnessTtlSecondsOverride, lostInstances);
        var (pluginTypeId, pluginDisplayName) = ResolvePlugin(source, pluginsById);

        var canonical = CanonicalDeviceStateReader.Read(source);
        var descriptor = ChannelLabelOverrides.Apply(
            DeviceProjection.DeserializeAvailabilityDescriptor(source.CurrentState?.CapabilityDescriptorJson), source.ChannelLabels);

        return new PhysicalDeviceSummaryResponse(
            source.Id,
            device.Id,
            device.FriendlyName,
            source.DisplayName,
            source.ReportedName,
            source.FriendlyName,
            source.ExternalId,
            source.DeviceType,
            health.ToString(),
            label,
            device.ActiveSourceId == source.Id,
            source.Priority,
            device.RoomId,
            device.Room?.Name,
            pluginTypeId,
            pluginDisplayName,
            source.CurrentState?.CapturedAtUtc,
            lastHeardAtUtc,
            lastHeardAtUtc,
            access,
            descriptor,
            DeviceProjection.BuildCanonicalState(canonical, descriptor));
    }

    private static PhysicalDeviceDetailResponse MapDetail(
        LogicalDevice device,
        DeviceSource source,
        IReadOnlyList<DeviceCommandLog> recentCommands,
        EffectiveDeviceAccessResponse access,
        DateTimeOffset now,
        AutomationFreshnessOptions freshness,
        IReadOnlyDictionary<Guid, (string TypeId, string Name)> pluginsById,
        IReadOnlySet<Guid> lostInstances)
    {
        var (health, label, lastHeardAtUtc) = PresentSource(source, now, freshness, device.FreshnessTtlSecondsOverride, lostInstances);
        var (pluginTypeId, pluginDisplayName) = ResolvePlugin(source, pluginsById);

        var canonical = CanonicalDeviceStateReader.Read(source);
        var descriptor = ChannelLabelOverrides.Apply(
            DeviceProjection.DeserializeAvailabilityDescriptor(source.CurrentState?.CapabilityDescriptorJson), source.ChannelLabels);

        return new PhysicalDeviceDetailResponse(
            source.Id,
            device.Id,
            device.FriendlyName,
            source.DisplayName,
            source.ReportedName,
            source.FriendlyName,
            source.ExternalId,
            source.DeviceType,
            source.FirmwareVersion,
            health.ToString(),
            label,
            device.ActiveSourceId == source.Id,
            source.Priority,
            device.RoomId,
            device.Room?.Name,
            pluginTypeId,
            pluginDisplayName,
            source.CurrentState?.CapturedAtUtc,
            lastHeardAtUtc,
            lastHeardAtUtc,
            source.CurrentState?.RawPayloadJson?.RootElement,
            access,
            source.Capabilities
                .OrderBy(capability => capability.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(capability => new DeviceCapabilityResponse(
                    capability.CapabilityKey,
                    capability.DisplayName,
                    null,
                    capability.IsControllable,
                    null,
                    null))
                .ToArray(),
            DeviceProjection.MapUnmappedProperties(canonical?.Device.UnmappedProperties),
            recentCommands
                .Select(entry => new DeviceCommandLogResponse(
                    entry.Id,
                    entry.CommandName,
                    entry.Status.ToString(),
                    entry.PayloadJson,
                    entry.FailureReason,
                    entry.CreatedAtUtc,
                    entry.CompletedAtUtc))
                .ToArray(),
            descriptor,
            DeviceProjection.BuildCanonicalState(canonical, descriptor));
    }
}
