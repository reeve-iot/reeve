using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed class CameraMotionGate(IBackendCluster cluster, ILogger<CameraMotionGate> logger) : ICameraMotionGate
{
    private readonly MotionOutageWarning outage = new(logger, "camera motion heartbeats are dropped until it answers.");
    private readonly ConcurrentDictionary<Guid, byte> refusedDevices = new();

    public async Task OnHeartbeatAsync(
        Guid logicalDeviceId, string? deviceType, DateTimeOffset? observedAtUtc, CancellationToken cancellationToken)
    {
        if (!MotionGateDecision.IsCameraType(deviceType))
        {
            if (refusedDevices.TryAdd(logicalDeviceId, 0))
            {
                logger.LogWarning(
                    "Device {DeviceId}: camera motion heartbeats are refused, the device is a {DeviceType}, not a camera.",
                    logicalDeviceId, deviceType ?? "unknown");
            }

            return;
        }

        try
        {
            await cluster.Grains.GetGrain<ICameraMotionGrain>(logicalDeviceId).HeartbeatAsync(observedAtUtc)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            outage.Succeeded();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            outage.Failed(exception);
        }
    }
}
