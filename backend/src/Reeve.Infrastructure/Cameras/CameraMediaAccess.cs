using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Cameras;
using Reeve.Application.Devices;
using Reeve.Application.Devices.Canonical;
using Reeve.Domain.Authorization;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.Cameras;

public sealed class CameraMediaAccess(
    ReeveDbContext dbContext,
    DeviceAccessContextProvider accessContexts,
    ISystemClock systemClock,
    ILiveDeviceStates liveStates) : ICameraMediaAccess
{
    public async Task<CameraMediaRoute?> ResolveAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken)
    {
        var device = await dbContext.LogicalDevices
            .AsNoTracking()
            .Include(entity => entity.Sources)
            .ThenInclude(source => source.CurrentState)
            .SingleOrDefaultAsync(entity => entity.Id == deviceId, cancellationToken);

        if (device is null)
        {
            throw new DeviceNotFoundException(deviceId);
        }

        var accessContext = await accessContexts.GetAsync(userId, cancellationToken);
        var now = systemClock.UtcNow;
        var access = DeviceAccessContextProvider.ResolveAccess(accessContext, deviceId, now);
        if (!access.CanView)
        {
            throw new DeviceAccessDeniedException(deviceId);
        }

        await accessContexts.EnsureDeviceWithinPatScopeAsync(deviceId, cancellationToken);

        if (!Enum.TryParse<DeviceType>(device.DeviceType, ignoreCase: true, out var deviceType)
            || deviceType != DeviceType.Camera)
        {
            return null;
        }

        await liveStates.ShowLiveAsync(device, cancellationToken);

        var activeSource = device.Sources.FirstOrDefault(source => source.Id == device.ActiveSourceId);
        return activeSource is null
            ? null
            : new CameraMediaRoute(
                activeSource.PluginInstanceId, activeSource.ExternalId, deviceType,
                CameraStillPrivacy.WithheldBy(CanonicalDeviceStateReader.Read(activeSource)))
            {
                ViewEndsAtUtc = accessContext.TimeWindows.TryGetValue(deviceId, out var windows)
                    ? AccessTimeWindows.ClosesAt(windows, now, accessContext.HomeTimeZoneId)
                    : null,
            };
    }
}
