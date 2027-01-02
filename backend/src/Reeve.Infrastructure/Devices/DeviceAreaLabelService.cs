using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Application;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices;

public sealed class DeviceAreaLabelService(
    ReeveDbContext dbContext,
    IAuthorizationService authorizationService,
    DeviceAccessContextProvider accessContexts,
    ISystemClock systemClock,
    IConfigView<DeviceState> deviceState) : IDeviceAreaLabelService
{
    private const string VacuumSelectedAreasKey = "vacuum.selectedAreas";

    public async Task<DeviceAreaLabelsResponse> GetAsync(Guid actorUserId, Guid deviceId, CancellationToken cancellationToken = default)
    {
        if (!deviceState.Current.Devices.ContainsKey(deviceId))
        {
            throw new DeviceNotFoundException(deviceId);
        }

        var context = await accessContexts.GetAsync(actorUserId, cancellationToken);
        if (!DeviceAccessContextProvider.ResolveAccess(context, deviceId, systemClock.UtcNow).CanView)
        {
            throw new DeviceNotFoundException(deviceId);
        }

        await EnsureWithinTokenScopeAsync(deviceId, cancellationToken);
        return await ReadAsync(deviceId, cancellationToken);
    }

    public async Task<DeviceAreaLabelsResponse> SetAsync(Guid actorUserId, Guid deviceId, SetDeviceAreaLabelRequest request, CancellationToken cancellationToken = default)
    {
        await authorizationService.EnsurePermissionAsync(actorUserId, PermissionCodes.DevicesManage, cancellationToken);
        var context = await accessContexts.GetAsync(actorUserId, cancellationToken);
        if (!DeviceAccessContextProvider.ResolveAccess(context, deviceId, systemClock.UtcNow).CanView)
        {
            throw new DeviceNotFoundException(deviceId);
        }

        await EnsureWithinTokenScopeAsync(deviceId, cancellationToken);

        var device = await dbContext.LogicalDevices.AsNoTracking()
            .Include(entity => entity.Sources).ThenInclude(source => source.CurrentState)
            .FirstOrDefaultAsync(entity => entity.Id == deviceId, cancellationToken)
            ?? throw new DeviceNotFoundException(deviceId);

        var areaId = DeviceAreaLabel.ValidateAreaId(request.AreaId, nameof(request));
        var label = string.IsNullOrWhiteSpace(request.Label) ? null : DeviceAreaLabel.Normalize(request.Label, DeviceAreaLabel.MaxLabelLength, nameof(request.Label));
        if (label is not null && !ReportedAreas(device).Contains(areaId))
        {
            throw new ArgumentException($"This device does not report an area '{areaId}'.", nameof(request));
        }

        var existing = await dbContext.DeviceAreaLabels
            .SingleOrDefaultAsync(entity => entity.LogicalDeviceId == deviceId && entity.AreaId == areaId, cancellationToken);
        if (existing?.Label == label)
        {
            return await ReadAsync(deviceId, cancellationToken);
        }

        if (label is null)
        {
            dbContext.DeviceAreaLabels.Remove(existing!);
        }
        else if (existing is not null)
        {
            existing.SetLabel(label);
        }
        else
        {
            dbContext.DeviceAreaLabels.Add(new DeviceAreaLabel(deviceId, areaId, label));
        }

        dbContext.AuditEntries.Add(new AuditEntry(
            Guid.NewGuid(), actorUserId, "devices.area-label.updated", "devices",
            $"Device '{deviceId}' area label updated.", JsonSerializer.Serialize(new { deviceId, areaId }), systemClock.UtcNow));
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505" })
        {
            throw new DuplicateResourceException("That area was named at the same moment. Try again.");
        }

        return await ReadAsync(deviceId, cancellationToken);
    }

    private static HashSet<string> ReportedAreas(LogicalDevice device) =>
        device.Sources
            .SelectMany(source => DeviceProjection.DeserializeAvailabilityDescriptor(source.CurrentState?.CapabilityDescriptorJson)?.Capabilities ?? [])
            .Where(capability => capability.Key == VacuumSelectedAreasKey)
            .SelectMany(capability => capability.AllowedTokens ?? [])
            .ToHashSet(StringComparer.Ordinal);

    private async Task EnsureWithinTokenScopeAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        if (!(await accessContexts.FilterWithinPatScopeAsync([deviceId], cancellationToken)).Contains(deviceId))
        {
            throw new DeviceNotFoundException(deviceId);
        }
    }

    private async Task<DeviceAreaLabelsResponse> ReadAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var rows = await dbContext.DeviceAreaLabels.AsNoTracking()
            .Where(entity => entity.LogicalDeviceId == deviceId)
            .ToListAsync(cancellationToken);
        return new DeviceAreaLabelsResponse(rows.ToDictionary(row => row.AreaId, row => row.Label, StringComparer.Ordinal));
    }
}
