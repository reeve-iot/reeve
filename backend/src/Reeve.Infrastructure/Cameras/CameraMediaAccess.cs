using System.Text.Json;
using Reeve.Application.Abstractions;
using Reeve.Application.Cameras;
using Reeve.Application.Devices;
using Reeve.Application.Devices.Canonical;
using Reeve.Domain.Authorization;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Plugins;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.Cameras;

public sealed class CameraMediaAccess(
    DeviceIngestViewCache deviceViews,
    DeviceAccessContextProvider accessContexts,
    ISystemClock systemClock,
    ILiveDeviceStates liveStates) : ICameraMediaAccess
{
    public async Task<CameraMediaRoute?> ResolveAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken)
    {
        var device = await deviceViews.GetAsync(deviceId, cancellationToken)
            ?? throw new DeviceNotFoundException(deviceId);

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

        if (device.ActiveSource is not { } active)
        {
            return null;
        }

        var readings = await liveStates.ReadAsync(
            [new AskedDevice(deviceId, [.. device.Sources.Select(source => source.Id)])], cancellationToken);
        var typedStateJson = readings[deviceId].Sources
            .FirstOrDefault(source => source.SourceId == active.Id)?.TypedStateJson;
        using var typedState = typedStateJson is null ? null : JsonDocument.Parse(typedStateJson);

        return new CameraMediaRoute(
            active.PluginInstanceId, active.ExternalId, deviceType,
            CameraStillPrivacy.WithheldBy(CanonicalDeviceStateReader.ReadTypedState(typedState, active.Descriptor)))
        {
            ViewEndsAtUtc = accessContext.TimeWindows.TryGetValue(deviceId, out var windows)
                ? AccessTimeWindows.ClosesAt(windows, now, accessContext.HomeTimeZoneId)
                : null,
        };
    }
}
