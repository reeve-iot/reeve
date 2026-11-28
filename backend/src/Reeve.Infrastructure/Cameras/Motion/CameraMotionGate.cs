using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;

namespace Reeve.Infrastructure.Cameras.Motion;

internal sealed class CameraMotionGate : ICameraMotionGate
{
    private readonly IMotionStretchStore store;
    private readonly IMotionStretchOpener opener;
    private readonly TimeProvider time;
    private readonly ILogger<CameraMotionGate> logger;
    private readonly RedisOutageWarning outage;
    private readonly CancellationToken hostStopping;
    private readonly ConcurrentDictionary<Guid, byte> refusedDevices = new();
    private readonly ConcurrentDictionary<Guid, MotionStretchRecord> unopened = new();

    public CameraMotionGate(
        IMotionStretchStore store,
        IMotionStretchOpener opener,
        TimeProvider time,
        IHostApplicationLifetime lifetime,
        ILogger<CameraMotionGate> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(opener);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(logger);
        this.store = store;
        this.opener = opener;
        this.time = time;
        hostStopping = lifetime.ApplicationStopping;
        this.logger = logger;
        outage = new RedisOutageWarning(logger, "camera motion heartbeats are dropped until it answers.");
    }

    public async Task OnHeartbeatAsync(
        Guid logicalDeviceId, string? deviceType, DateTimeOffset? observedAtUtc, CancellationToken cancellationToken)
    {
        var arrival = time.GetUtcNow();
        var isCamera = MotionGateDecision.IsCameraType(deviceType);

        if (MotionGateDecision.Decide(isCamera, observedAtUtc, arrival, window: null, existing: null) == HeartbeatDecision.Drop)
        {
            if (!isCamera && refusedDevices.TryAdd(logicalDeviceId, 0))
            {
                logger.LogWarning(
                    "Device {DeviceId}: camera motion heartbeats are refused, the device is a {DeviceType}, not a camera.",
                    logicalDeviceId, deviceType ?? "unknown");
            }

            return;
        }

        MotionStretchRecord? started;
        try
        {
            started = await ApplyAsync(logicalDeviceId, observedAtUtc, arrival, cancellationToken).ConfigureAwait(false);
            outage.Succeeded();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            outage.Failed(exception);
            return;
        }

        if (started is null)
        {
            return;
        }

        try
        {
            await opener.OpenAsync(logicalDeviceId, started.StretchId, started.Onset, arrival, hostStopping).ConfigureAwait(false);
        }
        catch (MotionStartAnnouncedException exception) when (!hostStopping.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Device {DeviceId}: motion stretch {StretchId} was announced, but its opening did not finish.", logicalDeviceId, started.StretchId);
        }
        catch (Exception exception) when (!hostStopping.IsCancellationRequested)
        {
            unopened[logicalDeviceId] = started;
            logger.LogWarning(exception, "Device {DeviceId}: motion stretch {StretchId} could not be opened; the next heartbeat of its run opens it.", logicalDeviceId, started.StretchId);
        }
    }

    private async Task<MotionStretchRecord?> ApplyAsync(
        Guid cameraId, DateTimeOffset? observedAtUtc, DateTimeOffset arrival, CancellationToken cancellationToken)
    {
        var window = await store.GetPtzWindowAsync(cameraId, cancellationToken).ConfigureAwait(false);
        var wouldStart = MotionGateDecision.Decide(true, observedAtUtc, arrival, window, existing: null);
        if (wouldStart == HeartbeatDecision.Drop)
        {
            return null;
        }

        var candidate = new MotionStretchRecord(
            Guid.NewGuid(),
            MotionGateDecision.ObservedAt(observedAtUtc, arrival),
            wouldStart == HeartbeatDecision.StartMasked ? MotionStretchMode.Masked : MotionStretchMode.Counted);

        MotionStretchRecord? running;
        try
        {
            running = await store.StartOrExtendAsync(cameraId, candidate, cancellationToken).ConfigureAwait(false);
        }
        catch when (candidate.Mode == MotionStretchMode.Counted)
        {
            unopened[cameraId] = candidate;
            throw;
        }

        if (running is null)
        {
            ForgetUnopened(cameraId);
            return candidate.Mode == MotionStretchMode.Counted ? candidate : null;
        }

        if (unopened.TryGetValue(cameraId, out var pending))
        {
            if (unopened.TryRemove(new KeyValuePair<Guid, MotionStretchRecord>(cameraId, pending)) && pending.StretchId == running.StretchId)
            {
                return pending;
            }
        }

        if (MotionGateDecision.Decide(true, observedAtUtc, arrival, window, running.Mode) == HeartbeatDecision.ExtendCounted)
        {
            await store.ExtendDueAsync(cameraId, running.StretchId, arrival + CameraMotionReporting.Hold, cancellationToken)
                .ConfigureAwait(false);
        }

        return null;
    }

    private void ForgetUnopened(Guid cameraId)
    {
        if (unopened.TryGetValue(cameraId, out var pending))
        {
            unopened.TryRemove(new KeyValuePair<Guid, MotionStretchRecord>(cameraId, pending));
        }
    }
}
