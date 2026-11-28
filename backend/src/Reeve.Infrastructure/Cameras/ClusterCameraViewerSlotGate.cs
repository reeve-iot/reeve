using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cameras;

internal sealed class ClusterCameraViewerSlotGate(IClusterSlots slots, ILogger<ClusterCameraViewerSlotGate> logger) : ICameraViewerSlotGate
{
    public TimeSpan SlotTtl { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan RenewInterval => SlotTtl / 3;

    private readonly ConcurrentDictionary<(string Key, string Id), Guid> held = new();

    private static string SlotKey(Guid deviceId, CameraSlotBudget budget) => budget == CameraSlotBudget.EventMedia
        ? $"camera-event-media:{deviceId:N}"
        : $"camera-viewer:{deviceId:N}";

    public async Task<bool> TryAcquireAsync(
        Guid deviceId,
        string slotToken,
        int maxConcurrent,
        CancellationToken cancellationToken,
        CameraSlotBudget budget = CameraSlotBudget.LiveViewer)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = SlotKey(deviceId, budget);
        try
        {
            switch (await slots.AcquireAsync(key, slotToken, maxConcurrent, SlotTtl, cancellationToken).ConfigureAwait(false))
            {
                case SlotAcquireResult.Acquired grant:
                    held[(key, slotToken)] = grant.Token;
                    return true;
                case SlotAcquireResult.Unknown:
                    logger.LogWarning("Camera {DeviceId}: viewer-slot acquire is unknown; admitting the viewer anyway (degrade-open).", deviceId);
                    return true;
                default:
                    return false;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await ReleaseAsync(deviceId, slotToken, budget).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (exception is not ArgumentException)
        {
            logger.LogWarning(exception,
                "Camera {DeviceId}: viewer-slot acquire failed; admitting the viewer anyway (degrade-open).", deviceId);
            return true;
        }
    }

    public async Task<CameraSlotRenewalResult> RenewAsync(
        Guid deviceId,
        string slotToken,
        int maxConcurrent,
        CameraSlotBudget budget = CameraSlotBudget.LiveViewer)
    {
        var key = SlotKey(deviceId, budget);
        try
        {
            if (held.TryGetValue((key, slotToken), out var token))
            {
                switch (await slots.RenewAsync(key, slotToken, token, SlotTtl).ConfigureAwait(false))
                {
                    case SlotRenewResult.Renewed:
                        return CameraSlotRenewalResult.Renewed;
                    case SlotRenewResult.NotServing:
                        held.TryRemove((key, slotToken), out _);
                        return CameraSlotRenewalResult.Refused;
                    case SlotRenewResult.Unknown:
                        return CameraSlotRenewalResult.Unavailable;
                    default:
                        held.TryRemove((key, slotToken), out _);
                        break;
                }
            }

            switch (await slots.AcquireAsync(key, slotToken, maxConcurrent, SlotTtl).ConfigureAwait(false))
            {
                case SlotAcquireResult.Acquired grant:
                    held[(key, slotToken)] = grant.Token;
                    return CameraSlotRenewalResult.Reclaimed;
                case SlotAcquireResult.Unknown:
                    return CameraSlotRenewalResult.Unavailable;
                default:
                    return CameraSlotRenewalResult.Refused;
            }
        }
        catch (Exception exception) when (exception is not ArgumentException)
        {
            logger.LogWarning(exception,
                "Camera {DeviceId}: viewer-slot renew failed for token {SlotToken}.", deviceId, slotToken);
            return CameraSlotRenewalResult.Unavailable;
        }
    }

    public async Task ReleaseAsync(Guid deviceId, string slotToken, CameraSlotBudget budget = CameraSlotBudget.LiveViewer)
    {
        var key = SlotKey(deviceId, budget);
        Guid? token = held.TryRemove((key, slotToken), out var removed) ? removed : null;
        try
        {
            await slots.ReleaseAsync(key, slotToken, token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "Camera {DeviceId}: viewer-slot release failed for token {SlotToken}; the slot TTL will reclaim it.",
                deviceId, slotToken);
        }
    }
}
