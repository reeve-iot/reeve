using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Household;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility;

internal sealed class UtilityMeterService(
    ReeveDbContext dbContext,
    ISystemClock clock,
    DeviceAccessContextProvider accessContexts,
    IObjectFindings findings,
    IMeterSourceWriteGuard sourceWriteGuard,
    IDeviceService deviceService,
    IOptions<AutomationFreshnessOptions>? freshnessOptions = null) : IUtilityMeterService
{
    private static readonly HashSet<string> KnownBooleanKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "state", "contact", "occupancy", "presence", "water_leak", "smoke", "gas", "carbon_monoxide",
        "lock_state", "battery_low", "tamper", "vibration", "alarm", "moving"
    };

    public async Task<IReadOnlyCollection<UtilityMeterResponse>> GetMetersAsync(Guid userId, CancellationToken ct = default)
    {
        var meters = await dbContext.UtilityMeters
            .AsNoTracking()
            .Include(m => m.Location)
            .OrderBy(m => m.Name)
            .ToListAsync(ct);

        var unavailable = await UnavailableSourceDevicesAsync(meters.Select(m => m.SourceDeviceId).Distinct().ToList(), ct);
        return meters.Select(meter => MapToResponse(meter, unavailable)).ToList();
    }

    public async Task<UtilityMeterResponse> GetMeterAsync(Guid userId, Guid meterId, CancellationToken ct = default)
    {
        var meter = await dbContext.UtilityMeters
            .AsNoTracking()
            .Include(m => m.Location)
            .FirstOrDefaultAsync(m => m.Id == meterId, ct)
            ?? throw new UtilityMeterNotFoundException(meterId);

        return MapToResponse(meter, await UnavailableSourceDevicesAsync([meter.SourceDeviceId], ct));
    }

    public async Task<UtilityMeterResponse> CreateMeterAsync(Guid userId, CreateUtilityMeterRequest request, CancellationToken ct = default)
    {
        await EnsureReferencesExistAsync(request.SourceDeviceId, request.LocationId, request.ParentMeterId, ct);

        var meter = new UtilityMeter(
            Guid.NewGuid(),
            request.Name,
            UtilityEnum.Parse<Domain.Entities.UtilityType>(request.UtilityType, nameof(request.UtilityType)),
            request.SourceDeviceId,
            request.SourceProperty,
            request.Unit,
            UtilityEnum.Parse<Domain.Entities.MeasurementKind>(request.MeasurementKind, nameof(request.MeasurementKind)),
            request.LocationId,
            request.ParentMeterId,
            request.IncludeInCalculations,
            request.Description,
            clock.UtcNow,
            request.MeasuresWholeSupply ?? false);
        await EnsureSoleSupplyMeterOfItsDeviceAsync(meter, ct);

        dbContext.UtilityMeters.Add(meter);
        await sourceWriteGuard.WriteAsync(meter.SourceDeviceId, () => SaveAndSettleAsync(meter.Id, ct), ct);

        if (meter.LocationId.HasValue)
        {
            await dbContext.Entry(meter).Reference(m => m.Location).LoadAsync(ct);
        }

        return MapToResponse(meter, await UnavailableSourceDevicesAsync([meter.SourceDeviceId], ct));
    }

    public async Task<UtilityMeterResponse> UpdateMeterAsync(Guid userId, Guid meterId, UpdateUtilityMeterRequest request, CancellationToken ct = default)
    {
        var meter = await dbContext.UtilityMeters
            .FirstOrDefaultAsync(m => m.Id == meterId, ct)
            ?? throw new UtilityMeterNotFoundException(meterId);

        await EnsureReferencesExistAsync(request.SourceDeviceId, request.LocationId, request.ParentMeterId, ct);
        await EnsureNotItsOwnAncestorAsync(meterId, request.ParentMeterId, ct);

        var repointed = meter.SourceDeviceId != request.SourceDeviceId;
        meter.Update(
            request.Name,
            UtilityEnum.Parse<Domain.Entities.UtilityType>(request.UtilityType, nameof(request.UtilityType)),
            request.SourceDeviceId,
            request.SourceProperty,
            request.Unit,
            UtilityEnum.Parse<Domain.Entities.MeasurementKind>(request.MeasurementKind, nameof(request.MeasurementKind)),
            request.LocationId,
            request.ParentMeterId,
            request.IncludeInCalculations,
            request.Description,
            clock.UtcNow,
            request.MeasuresWholeSupply ?? meter.MeasuresWholeSupply);
        await EnsureSoleSupplyMeterOfItsDeviceAsync(meter, ct);

        if (dbContext.ChangeTracker.HasChanges())
            await StoreAsync(meter, repointed, ct);

        if (meter.LocationId.HasValue)
        {
            await dbContext.Entry(meter).Reference(m => m.Location).LoadAsync(ct);
        }

        return MapToResponse(meter, await UnavailableSourceDevicesAsync([meter.SourceDeviceId], ct));
    }

    private Task StoreAsync(UtilityMeter meter, bool repointed, CancellationToken ct) =>
        repointed
            ? sourceWriteGuard.WriteAsync(meter.SourceDeviceId, () => SaveAndSettleAsync(meter.Id, ct), ct)
            : LogicalDeviceRemoval.RunAtomicallyAsync(dbContext, () => SaveAndSettleAsync(meter.Id, ct), ct);

    private async Task SaveAndSettleAsync(Guid meterId, CancellationToken ct)
    {
        await findings.LockAsync(ct);
        await dbContext.SaveChangesAsync(ct);
        var references = await new UtilityMeterReferenceSource(dbContext).ReadForObjectsAsync([meterId], ct);
        await findings.SettleAsync([new FindingObject(UtilityMeterReferenceSource.ReferenceObjectType, meterId)],
            references, clock.UtcNow, ct);
    }

    private async Task EnsureSoleSupplyMeterOfItsDeviceAsync(UtilityMeter meter, CancellationToken ct)
    {
        if (!meter.MeasuresWholeSupply) return;

        var other = await dbContext.UtilityMeters
            .Where(m => m.Id != meter.Id && m.MeasuresWholeSupply && m.SourceDeviceId == meter.SourceDeviceId)
            .Select(m => m.Name)
            .FirstOrDefaultAsync(ct);
        if (other is not null)
            throw new ArgumentException($"\"{other}\" already measures the whole supply on this device. Clear it there first.");
    }

    public async Task DeleteMeterAsync(Guid userId, Guid meterId, CancellationToken ct = default)
    {
        var meter = await dbContext.UtilityMeters
            .FirstOrDefaultAsync(m => m.Id == meterId, ct)
            ?? throw new UtilityMeterNotFoundException(meterId);

        dbContext.UtilityMeters.Remove(meter);
        await LogicalDeviceRemoval.RunAtomicallyAsync(dbContext, () => SaveAndSettleAsync(meterId, ct), ct);
    }

    private async Task EnsureReferencesExistAsync(Guid sourceDeviceId, Guid? locationId, Guid? parentMeterId, CancellationToken ct)
    {
        if (!await dbContext.LogicalDevices.AnyAsync(d => d.Id == sourceDeviceId, ct))
        {
            throw new LogicalDeviceNotFoundException(sourceDeviceId);
        }

        if (locationId.HasValue
            && !await dbContext.Rooms.AnyAsync(r => r.Id == locationId.Value, ct))
        {
            throw new RoomNotFoundException(locationId.Value);
        }

        if (parentMeterId.HasValue
            && !await dbContext.UtilityMeters.AnyAsync(m => m.Id == parentMeterId.Value, ct))
        {
            throw new UtilityMeterNotFoundException(parentMeterId.Value);
        }
    }

    private async Task EnsureNotItsOwnAncestorAsync(Guid meterId, Guid? parentMeterId, CancellationToken ct)
    {
        if (parentMeterId is null)
        {
            return;
        }

        var parents = await CountedMeters.LoadParentsAsync(dbContext, ct);
        var ancestor = parentMeterId;
        for (var step = 0; ancestor is { } id && step <= parents.Count; step++)
        {
            if (id == meterId)
            {
                throw new ArgumentException("A meter cannot be its own parent or sit behind one of its own sub-meters.");
            }

            ancestor = parents.GetValueOrDefault(id);
        }
    }

    public async Task<IReadOnlyCollection<AvailableMeterPropertyResponse>> GetAvailablePropertiesAsync(Guid userId, CancellationToken ct = default)
    {
        var accessContext = await accessContexts.GetAsync(userId, ct);

        IQueryable<LogicalDevice> deviceQuery = dbContext.LogicalDevices
            .AsNoTracking()
            .Include(d => d.Capabilities)
            .Include(d => d.Room);

        if (!accessContext.BaseCanView)
        {
            var deviceIdsWithOverrides = accessContext.Overrides.Keys.ToArray();
            deviceQuery = deviceQuery.Where(d => deviceIdsWithOverrides.Contains(d.Id));
        }

        var devices = await deviceQuery
            .OrderBy(d => d.FriendlyName)
            .ToListAsync(ct);

        var results = new List<AvailableMeterPropertyResponse>();

        foreach (var device in devices)
        {
            if (!ResolveCanView(accessContext, device.Id)) continue;

            var numericCaps = device.Capabilities
                .Where(IsLikelyNumeric)
                .OrderBy(c => c.FriendlyName ?? c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.CapabilityKey, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var cap in numericCaps)
            {
                var classification = UtilityPropertyClassifier.Classify(cap.CapabilityKey, cap.Unit);

                results.Add(new AvailableMeterPropertyResponse(
                    device.Id,
                    device.FriendlyName,
                    cap.CapabilityKey,
                    cap.FriendlyName ?? cap.DisplayName,
                    cap.Unit,
                    device.RoomId,
                    device.Room?.Name,
                    classification.MatchingUtilityTypes,
                    classification.SuggestedMeasurementKind));
            }
        }

        return results;
    }

    public Task<MainMeterDevicesResponse> GetMainMeterDevicesAsync(Guid userId, CancellationToken ct = default) =>
        new HomeElectricityReader(dbContext, clock, accessContexts, deviceService, freshnessOptions?.Value ?? new AutomationFreshnessOptions())
            .ReadAsync(userId, ct);

    private static bool ResolveCanView(UserAccessContext context, Guid deviceId)
    {
        if (context.Overrides.TryGetValue(deviceId, out var mode))
            return mode != DeviceAccessOverrideMode.Hidden;
        return context.BaseCanView;
    }

    private static bool IsLikelyNumeric(DeviceCapability cap)
    {
        if (cap.AllowedValuesJson is not null) return false;
        if (KnownBooleanKeys.Contains(cap.CapabilityKey)) return false;
        return !CanonicalCapabilityRoles.IsChannelState(cap.CapabilityKey);
    }

    private async Task<IReadOnlySet<Guid>> UnavailableSourceDevicesAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct) =>
        deviceIds.Count == 0 ? new HashSet<Guid>() : (await dbContext.LogicalDevices.AsNoTracking()
            .Where(device => deviceIds.Contains(device.Id) && device.Sources.All(source => source.Health == SourceHealth.Offline))
            .Select(device => device.Id)
            .ToListAsync(ct)).ToHashSet();

    private static UtilityMeterResponse MapToResponse(UtilityMeter meter, IReadOnlySet<Guid> unavailableSourceDevices) => new(
        meter.Id,
        meter.Name,
        meter.UtilityType.ToString(),
        meter.SourceDeviceId,
        meter.SourceProperty,
        meter.Unit,
        meter.MeasurementKind.ToString(),
        meter.LocationId,
        meter.Location?.Name,
        meter.ParentMeterId,
        meter.IncludeInCalculations,
        meter.Description,
        meter.CreatedAtUtc,
        meter.UpdatedAtUtc,
        !unavailableSourceDevices.Contains(meter.SourceDeviceId),
        meter.MeasuresWholeSupply);
}
