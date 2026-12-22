using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginDeviceEventContribution(
    Guid pluginInstanceId,
    PluginDeviceTypeScope scope,
    IPluginDeviceOwnershipIndex ownershipIndex,
    DeviceIngestViewCache deviceViews,
    IContributedDeviceEventSink? sink,
    ILogger logger) : IDeviceEventContribution
{
    public async Task<bool> ContributeEventAsync(
        Guid deviceId, DeviceEventOccurredEvent @event, DateTimeOffset? observedAtUtc, CancellationToken ct)
    {
        if (sink is null)
        {
            return false;
        }

        if (!DeviceEventTypeTokens.KnownTypes.Contains(@event.EventType) && @event.EventType != BabyMonitorSoundIngest.ListeningEventType)
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: refused a contributed event onto {DeviceId} — {EventType} is not a known event type.",
                pluginInstanceId, deviceId, @event.EventType);
            return false;
        }

        if (HostOnlyDeviceEvents.IsHostOnly(@event.EventType))
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: refused a contributed event onto {DeviceId} — {EventType} is published only by the host.",
                pluginInstanceId, deviceId, @event.EventType);
            return false;
        }

        if (!PluginDeviceVisibility.IsVisible(
                pluginInstanceId, scope, ownershipIndex, deviceId,
                PluginDeviceVisibility.ResolveStoredType(ownershipIndex, deviceId)))
        {
            return false;
        }

        var device = await deviceViews.GetAsync(deviceId, ct);
        if (device is null || !PluginDeviceVisibility.IsVisible(pluginInstanceId, scope, ownershipIndex, deviceId, device.DeviceType))
        {
            return false;
        }

        if (@event.EventType is DeviceEventTypeTokens.CameraMotionDetected or BabyMonitorSoundIngest.ListeningEventType && !MotionGateDecision.IsCameraType(device.DeviceType))
        {
            logger.LogWarning(
                "Plugin instance {InstanceId}: refused a contributed {EventType} onto {DeviceId} — it is a {DeviceType}, not a camera.",
                pluginInstanceId, @event.EventType, deviceId, device.DeviceType);
            return false;
        }

        await sink.ContributeEventOntoDeviceAsync(deviceId, @event, observedAtUtc, ct);
        return true;
    }
}
