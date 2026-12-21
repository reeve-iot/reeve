using Reeve.Application.Authorization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Application;
using Reeve.Application.Devices;
using Reeve.Application.Devices.Canonical;
using Reeve.Application.Configuration;
using Reeve.Application.Household;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Household;

public sealed class HouseholdService(
    ReeveDbContext dbContext,
    IAuthorizationService authorizationService,
    ISystemClock systemClock,
    IOptions<BabyMonitorOptions> babyMonitorOptions,
    SessionLossReader sessionLoss,
    IFeatureConfig<HomeConfig> homeConfig,
    IConfigChangeWriter changeWriter,
    ICurrentUserAccessor currentUserAccessor,
    ReeveReadDbContext? readDbContext = null,
    IDeviceRealtimeNotifier? realtimeNotifier = null,
    IOptions<AutomationFreshnessOptions>? freshnessOptions = null) : IHouseholdService
{
    private readonly ReeveDbContext dbContext = dbContext;
    private readonly ReeveDbContext readDbContext = readDbContext ?? dbContext;
    private readonly IAuthorizationService authorizationService = authorizationService;
    private readonly ISystemClock systemClock = systemClock;
    private readonly bool babyMonitorEnabled = babyMonitorOptions.Value.Enabled;
    private readonly IDeviceRealtimeNotifier? realtimeNotifier = realtimeNotifier;
    private readonly AutomationFreshnessOptions freshnessOptions = freshnessOptions?.Value ?? new AutomationFreshnessOptions();

    public async Task<IReadOnlyCollection<RoomResponse>> GetRoomsAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.RoomsView, cancellationToken);

        var deviceCountsByRoom = await readDbContext.LogicalDevices
            .Where(d => d.RoomId != null)
            .GroupBy(d => d.RoomId!.Value)
            .Select(g => new { RoomId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.RoomId, x => x.Count, cancellationToken);

        var meterCountsByRoom = await readDbContext.UtilityMeters
            .Where(m => m.LocationId != null)
            .GroupBy(m => m.LocationId!.Value)
            .Select(g => new { RoomId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.RoomId, x => x.Count, cancellationToken);

        var rooms = await readDbContext.Rooms
            .OrderBy(r => r.SortOrder)
            .ThenBy(r => r.Name)
            .ToListAsync(cancellationToken);

        return rooms.Select(r => new RoomResponse(r.Id, r.Name, r.SortOrder, r.Icon, deviceCountsByRoom.GetValueOrDefault(r.Id),
            meterCountsByRoom.GetValueOrDefault(r.Id))).ToList();
    }

    public async Task<RoomResponse> CreateRoomAsync(Guid actorUserId, CreateRoomRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.RoomsManage, cancellationToken);

        var room = new Room(Guid.NewGuid(), SeedIds.HomeId, request.Name, request.SortOrder, request.Icon, systemClock.UtcNow);
        dbContext.Rooms.Add(room);
        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "rooms.created", "rooms", $"Room '{room.Name}' created.", new { room.Id, room.Name, room.SortOrder, room.Icon }));

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505" })
        {
            throw new DuplicateResourceException("A room with that name already exists.");
        }

        return new RoomResponse(room.Id, room.Name, room.SortOrder, room.Icon, 0, 0);
    }

    public async Task<RoomResponse> UpdateRoomAsync(Guid actorUserId, Guid roomId, UpdateRoomRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.RoomsManage, cancellationToken);

        var room = await dbContext.Rooms.SingleOrDefaultAsync(entity => entity.Id == roomId, cancellationToken)
            ?? throw new RoomNotFoundException(roomId);
        room.UpdateMetadata(request.Name, request.SortOrder, request.Icon);
        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "rooms.updated", "rooms", $"Room '{room.Name}' updated.", new { room.Id, room.Name, room.SortOrder, room.Icon }));

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505" })
        {
            throw new DuplicateResourceException("A room with that name already exists.");
        }

        var deviceCount = await dbContext.LogicalDevices.CountAsync(entity => entity.RoomId == room.Id, cancellationToken);
        var meterCount = await dbContext.UtilityMeters.CountAsync(entity => entity.LocationId == room.Id, cancellationToken);
        return new RoomResponse(room.Id, room.Name, room.SortOrder, room.Icon, deviceCount, meterCount);
    }

    public async Task DeleteRoomAsync(Guid actorUserId, Guid roomId, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.RoomsManage, cancellationToken);

        var room = await dbContext.Rooms.SingleOrDefaultAsync(entity => entity.Id == roomId, cancellationToken)
            ?? throw new RoomNotFoundException(roomId);
        var devices = await dbContext.LogicalDevices.Where(entity => entity.RoomId == roomId).ToListAsync(cancellationToken);
        foreach (var device in devices)
        {
            device.AssignRoom(null, EnsureMonotonicTimestamp(systemClock.UtcNow, device.UpdatedAtUtc));
        }

        dbContext.Rooms.Remove(room);
        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "rooms.deleted", "rooms", $"Room '{room.Name}' deleted.", new { room.Id, room.Name, UnassignedDeviceIds = devices.Select(device => device.Id).ToArray() }));
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<DeviceAssignmentResponse> UpdateDeviceAssignmentAsync(Guid actorUserId, Guid deviceId, UpdateDeviceAssignmentRequest request, CancellationToken cancellationToken = default)
    {
        await EnsureCanManageDeviceAsync(actorUserId, deviceId, cancellationToken);

        var device = await dbContext.LogicalDevices.SingleOrDefaultAsync(entity => entity.Id == deviceId, cancellationToken)
            ?? throw new Reeve.Application.Devices.DeviceNotFoundException(deviceId);

        if (request.RoomId.HasValue && !await dbContext.Rooms.AnyAsync(entity => entity.Id == request.RoomId.Value, cancellationToken))
        {
            throw new RoomNotFoundException(request.RoomId.Value);
        }

        var now = EnsureMonotonicTimestamp(systemClock.UtcNow, device.UpdatedAtUtc);
        device.AssignRoom(request.RoomId, now);
        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "devices.assignment.updated", "devices", $"Device '{device.FriendlyName}' assignment updated.", new { device.Id, request.RoomId }));
        await dbContext.SaveChangesAsync(cancellationToken);

        return new DeviceAssignmentResponse(device.Id, device.RoomId, device.UpdatedAtUtc);
    }

    public async Task<DeviceMetadataResponse> UpdateDeviceMetadataAsync(Guid actorUserId, Guid deviceId, UpdateDeviceMetadataRequest request, CancellationToken cancellationToken = default)
    {
        await EnsureCanManageDeviceAsync(actorUserId, deviceId, cancellationToken);

        var editsLabels = request.CapabilityFriendlyNames?.Keys.Any(key => TryClassifyGangKey(key, out _, out _)) == true;
        await using var labelTransaction = editsLabels ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        if (editsLabels) await DeviceModelAdvisoryLocks.AcquireAsync(dbContext, [deviceId], cancellationToken);

        var device = await dbContext.LogicalDevices
            .Include(entity => entity.Capabilities)
            .Include(entity => entity.ChannelLabels)
            .SingleOrDefaultAsync(entity => entity.Id == deviceId, cancellationToken)
            ?? throw new Reeve.Application.Devices.DeviceNotFoundException(deviceId);
        device.Rename(request.FriendlyName, EnsureMonotonicTimestamp(systemClock.UtcNow, device.UpdatedAtUtc));

        if (request.FreshnessTtlSecondsOverride is not null)
        {
            device.SetFreshnessTtlSecondsOverride(
                request.FreshnessTtlSecondsOverride,
                EnsureMonotonicTimestamp(systemClock.UtcNow, device.UpdatedAtUtc));
        }

        if (request.CapabilityFriendlyNames is not null)
        {
            ApplyCapabilityFriendlyNames(device, deviceId, request.CapabilityFriendlyNames);
        }

        var criticalKeysChanged = request.CriticalCapabilities is not null && ApplyCriticalCapabilities(device, request.CriticalCapabilities);

        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "devices.metadata.updated", "devices", $"Device '{device.Id}' metadata updated.", new { device.Id, device.FriendlyName }));
        await SaveDeviceMetadataAsync(cancellationToken);

        if (labelTransaction is not null) await labelTransaction.CommitAsync(cancellationToken);

        if (criticalKeysChanged)
        {
            await NotifyCriticalCapabilityChangeAsync(device, cancellationToken);
        }

        return BuildDeviceMetadataResponse(device);
    }

    private void ApplyCapabilityFriendlyNames(LogicalDevice device, Guid deviceId, IReadOnlyDictionary<string, string?> capabilityFriendlyNames)
    {
        var capabilityMap = device.Capabilities.ToDictionary(c => c.CapabilityKey, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, name) in capabilityFriendlyNames)
        {
            EnsureValidCapabilityFriendlyName(key, name);

            if (TryClassifyGangKey(key, out var root, out var index))
            {
                var existing = device.ChannelLabels.FirstOrDefault(
                    l => string.Equals(l.CapabilityKey, root, StringComparison.Ordinal) && l.ChannelIndex == index);

                if (string.IsNullOrWhiteSpace(name))
                {
                    if (existing is not null)
                    {
                        dbContext.DeviceChannelLabels.Remove(existing);
                    }
                }
                else if (existing is not null)
                {
                    existing.SetFriendlyName(name);
                }
                else
                {
                    dbContext.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), deviceId, root, index, name));
                }

                continue;
            }

            if (capabilityMap.TryGetValue(key, out var capability))
            {
                capability.SetFriendlyName(name);
            }
        }
    }

    private static bool ApplyCriticalCapabilities(LogicalDevice device, IReadOnlyDictionary<string, bool> criticalCapabilities)
    {
        var before = ParseCriticalKeys(device.CriticalCapabilityKeysJson);
        var set = new HashSet<string>(before, StringComparer.Ordinal);
        foreach (var (key, isCritical) in criticalCapabilities)
        {
            EnsureValidCriticalCapabilityKey(key);

            if (isCritical)
            {
                set.Add(key.Trim());
            }
            else
            {
                set.Remove(key.Trim());
            }
        }

        device.SetCriticalCapabilityKeys(set);
        return !before.SetEquals(ParseCriticalKeys(device.CriticalCapabilityKeysJson));
    }

    private async Task SaveDeviceMetadataAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SaveWithDuplicateTranslationAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
            when (DatabaseContention.IsLostOptimisticRace(ex) && ex.Entries.Count > 0
                  && ex.Entries.All(entry => entry.Entity is DeviceChannelLabel && entry.State == EntityState.Deleted))
        {
            foreach (var entry in ex.Entries)
            {
                entry.State = EntityState.Detached;
            }

            await SaveWithDuplicateTranslationAsync(cancellationToken);
        }
    }

    private static DeviceMetadataResponse BuildDeviceMetadataResponse(LogicalDevice device)
    {
        var capabilityFriendlyNames = device.Capabilities
            .Where(c => c.FriendlyName is not null)
            .ToDictionary(c => c.CapabilityKey, c => c.FriendlyName);

        foreach (var label in device.ChannelLabels)
        {
            capabilityFriendlyNames[$"{label.CapabilityKey}[{label.ChannelIndex}].isOn"] = label.FriendlyName;
        }

        var criticalCapabilities = ParseCriticalKeys(device.CriticalCapabilityKeysJson)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();

        return new DeviceMetadataResponse(device.Id, device.FriendlyName, capabilityFriendlyNames, device.UpdatedAtUtc, criticalCapabilities)
        {
            FreshnessTtlSecondsOverride = device.FreshnessTtlSecondsOverride,
        };
    }

    private async Task EnsureCanManageDeviceAsync(Guid actorUserId, Guid deviceId, CancellationToken cancellationToken)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.DevicesManage, cancellationToken);
        if (!(await authorizationService.GetEffectiveDeviceAccessAsync(actorUserId, deviceId, cancellationToken)).CanView
            || (currentUserAccessor.Principal is { } principal
                && !await authorizationService.IsDeviceWithinPatScopeAsync(principal, deviceId, cancellationToken)))
        {
            throw new Reeve.Application.Devices.DeviceNotFoundException(deviceId);
        }
    }

    private async Task NotifyCriticalCapabilityChangeAsync(LogicalDevice device, CancellationToken cancellationToken)
    {
        if (realtimeNotifier is null)
        {
            return;
        }

        try
        {
            var projection = await readDbContext.LogicalDevices
                .AsNoTracking()
                .Include(entity => entity.Sources)
                .ThenInclude(source => source.CurrentState)
                .SingleOrDefaultAsync(entity => entity.Id == device.Id, cancellationToken);

            var currentState = projection?.CurrentState;
            var descriptor = CriticalCapabilityOverrides.Apply(
                ChannelLabelOverrides.Apply(
                    DeviceProjection.DeserializeAvailabilityDescriptor(currentState?.CapabilityDescriptorJson),
                    device.ChannelLabels),
                device.CriticalCapabilityKeysJson);

            var now = systemClock.UtcNow;
            var availability = projection?.Availability ?? DeviceAvailability.Unknown;
            var lastSeen = currentState?.LastSeenAtUtc;
            var sessionLost = projection?.PluginInstanceId is { } pluginInstanceId
                && (await sessionLoss.ReadLostAsync([pluginInstanceId], cancellationToken)).Contains(pluginInstanceId);

            var canonicalState = projection is null ? null : CanonicalDeviceStateReader.Read(projection);
            await realtimeNotifier.NotifyDeviceStateChangedAsync(
                new DeviceStateChangedEvent(
                    device.Id,
                    currentState?.RawPayloadJson?.RootElement,
                    currentState?.CapturedAtUtc ?? now,
                    lastSeen ?? now,
                    DeviceFreshnessLabel.Compute(availability, lastSeen, now, DeviceFreshnessLabel.ResolveTtl(device.DeviceType, this.freshnessOptions, device.FreshnessTtlSecondsOverride), sessionLost),
                    device.DeviceType,
                    AvailabilityDescriptor: descriptor,
                    CanonicalState: canonicalState is null ? null : CanonicalDeviceStateMap.Build(canonicalState, descriptor))
                {
                    Silent = DeviceFreshnessLabel.IsSilent(device.DeviceType, lastSeen, now, this.freshnessOptions),
                },
                cancellationToken);
        }
        catch (Exception)
        {
        }
    }

    private async Task SaveWithDuplicateTranslationAsync(CancellationToken cancellationToken)
    {
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505" })
        {
            throw new DuplicateResourceException("A channel label for that capability already exists.");
        }
    }

    internal static bool TryClassifyGangKey(string key, out string root, out int index)
    {
        root = string.Empty;
        index = 0;
        if (!CanonicalPropertyKey.TryParse(key, out var deviceTypePath, out index, out _))
            return false;
        if (deviceTypePath.Length + ".channels".Length > MaxGangRootLength)
        {
            root = string.Empty;
            index = 0;
            return false;
        }
        root = $"{deviceTypePath}.channels";
        return true;
    }

    private const int MaxGangRootLength = 100;

    private const int MaxCapabilityFriendlyNameLength = 200;

    private static void EnsureValidCapabilityFriendlyName(string key, string? name)
    {
        if (name is null)
        {
            return;
        }

        if (name.Length > MaxCapabilityFriendlyNameLength)
        {
            throw new ArgumentException(
                $"Friendly name for capability '{key}' exceeds the maximum length of {MaxCapabilityFriendlyNameLength} characters.");
        }

        foreach (var character in name)
        {
            if (char.IsControl(character))
            {
                throw new ArgumentException(
                    $"Friendly name for capability '{key}' must not contain control characters.");
            }
        }
    }

    private const int MaxCriticalCapabilityKeyLength = 100;

    private static HashSet<string> ParseCriticalKeys(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        try
        {
            var keys = JsonSerializer.Deserialize<string[]>(json);
            return keys is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(keys, StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    private static void EnsureValidCriticalCapabilityKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Critical capability key is required.", nameof(key));
        }

        if (key.Length > MaxCriticalCapabilityKeyLength)
        {
            throw new ArgumentException(
                $"Critical capability key '{key}' exceeds the maximum length of {MaxCriticalCapabilityKeyLength} characters.");
        }

        foreach (var character in key)
        {
            if (char.IsControl(character))
            {
                throw new ArgumentException("Critical capability key must not contain control characters.");
            }
        }
    }

    public async Task<HomeResponse> GetHomeAsync(Guid actorUserId, CancellationToken cancellationToken = default)
    {
        var home = await dbContext.Homes.SingleOrDefaultAsync(entity => entity.Id == SeedIds.HomeId, cancellationToken)
            ?? throw new InvalidOperationException("Primary home not found.");

        var response = ToResponse(home);
        var permissionCodes = await authorizationService.GetPermissionCodesAsync(actorUserId, cancellationToken);
        return AuthorizationPolicyEvaluator.SeesHomeLocation(permissionCodes)
            ? response
            : response with { Latitude = null, Longitude = null };
    }

    public async Task<HomeResponse> UpdateHomeLocationAsync(Guid actorUserId, UpdateHomeLocationRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.HomeManage, cancellationToken);
        homeConfig.EnsureWritable();

        var home = await dbContext.Homes.SingleOrDefaultAsync(entity => entity.Id == SeedIds.HomeId, cancellationToken)
            ?? throw new InvalidOperationException("Primary home not found.");

        EnsureValidCoordinates(request.Latitude!.Value, request.Longitude!.Value);

        home.UpdateLocation(request.Latitude.Value, request.Longitude.Value, request.RadiusMeters);
        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "home.location.updated", "home", "Home location updated.", new { home.Id, home.Latitude, home.Longitude, home.RadiusMeters }));
        await changeWriter.WriteAsync([new ChangeEntry(HomeReconciler.Type)], () => dbContext.SaveChangesAsync(cancellationToken), cancellationToken);

        return ToResponse(home);
    }

    public async Task<HomeResponse> UpdateHomeSettingsAsync(Guid actorUserId, UpdateHomeSettingsRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.HomeManage, cancellationToken);
        homeConfig.EnsureWritable();

        if (request.BabyMonitorEnabled is { } requested && requested != babyMonitorEnabled)
        {
            throw new ArgumentException("The baby monitor is turned on by the BabyMonitor:Enabled deployment option.", nameof(request));
        }

        var home = await dbContext.Homes.SingleOrDefaultAsync(entity => entity.Id == SeedIds.HomeId, cancellationToken)
            ?? throw new HomeNotConfiguredException();

        EnsureValidTimeZone(request.TimeZoneId);
        if (request.Latitude is null != request.Longitude is null)
        {
            throw new ArgumentException("A home location needs both a latitude and a longitude, or neither.", nameof(request));
        }

        if (request.Latitude is { } latitude && request.Longitude is { } longitude)
        {
            EnsureValidCoordinates(latitude, longitude);
        }

        home.SetTimeZone(request.TimeZoneId);
        home.UpdateLocation(request.Latitude, request.Longitude, request.RadiusMeters);
        dbContext.AuditEntries.Add(CreateAudit(actorUserId, "home.settings.updated", "home", "Home settings updated.", new { home.Id, home.TimeZoneId, home.Latitude, home.Longitude, home.RadiusMeters }));
        await changeWriter.WriteAsync([new ChangeEntry(HomeReconciler.Type)], () => dbContext.SaveChangesAsync(cancellationToken), cancellationToken);

        return ToResponse(home);
    }

    private HomeResponse ToResponse(Home home)
    {
        var response = homeConfig.IsManaged && homeConfig.TryGet() is { } managed
            ? new HomeResponse(home.Id, managed.Name, managed.Latitude, managed.Longitude, managed.RadiusMeters, managed.TimeZoneId, home.CreatedAtUtc, managed.Locale, managed.Currency)
            : new HomeResponse(home.Id, home.Name, home.Latitude, home.Longitude, home.RadiusMeters, home.TimeZoneId, home.CreatedAtUtc, home.Locale, home.Currency);
        return response with
        {
            BabyMonitorEnabled = babyMonitorEnabled,
            HasLocation = response.Latitude is not null && response.Longitude is not null,
        };
    }

    private static void EnsureValidCoordinates(double latitude, double longitude)
    {
        if (latitude < -90.0 || latitude > 90.0)
        {
            throw new ArgumentException("Latitude must be between -90 and 90 degrees.", nameof(latitude));
        }

        if (longitude < -180.0 || longitude > 180.0)
        {
            throw new ArgumentException("Longitude must be between -180 and 180 degrees.", nameof(longitude));
        }
    }

    private static void EnsureValidTimeZone(string timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            throw new ArgumentException("Time zone is required.", nameof(timeZoneId));
        }

        try
        {
            TimeZoneInfo.FindSystemTimeZoneById(timeZoneId.Trim());
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new ArgumentException($"Time zone '{timeZoneId}' is not a recognized IANA or Windows timezone identifier.", nameof(timeZoneId));
        }
    }

    private AuditEntry CreateAudit(Guid actorUserId, string eventType, string scope, string description, object metadata)
    {
        return new AuditEntry(Guid.NewGuid(), actorUserId, eventType, scope, description, JsonSerializer.Serialize(metadata), systemClock.UtcNow);
    }

    private static DateTimeOffset EnsureMonotonicTimestamp(DateTimeOffset candidate, DateTimeOffset current)
    {
        if (candidate >= current)
        {
            return candidate;
        }

        return current.AddTicks(1);
    }
}
