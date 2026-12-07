using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Cameras.Motion;

internal interface IMotionEdgePublisher
{
    Task PublishStartedAsync(Guid cameraId, Guid stretchId, DateTimeOffset onset, CancellationToken cancellationToken);

    Task PublishStoppedAsync(Guid cameraId, Guid stretchId, DateTimeOffset lastHeartbeat, CancellationToken cancellationToken);
}

internal sealed class MotionEdgePublisher(DeviceEventEdgePublisher publisher) : IMotionEdgePublisher
{
    public async Task PublishStartedAsync(Guid cameraId, Guid stretchId, DateTimeOffset onset, CancellationToken cancellationToken)
    {
        var onFeed = false;
        try
        {
            await Publish(cameraId, DeviceEventTypeTokens.CameraMotionStarted, stretchId, onset, () => onFeed = true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (onFeed && !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            throw new MotionStartAnnouncedException(exception);
        }
    }

    public Task PublishStoppedAsync(Guid cameraId, Guid stretchId, DateTimeOffset lastHeartbeat, CancellationToken cancellationToken) =>
        Publish(cameraId, DeviceEventTypeTokens.CameraMotionStopped, stretchId, lastHeartbeat, reachedFeed: null, cancellationToken: cancellationToken);

    private Task Publish(
        Guid cameraId, string eventType, Guid stretchId, DateTimeOffset observed, Action? reachedFeed, CancellationToken cancellationToken)
    {
        observed = DateTimeOffset.FromUnixTimeMilliseconds(observed.ToUnixTimeMilliseconds());
        var payload = new DeviceEventPayload { EventId = stretchId.ToString("N") };
        var @event = new DeviceEventOccurredEvent(cameraId, eventType, payload, observed);
        return publisher.PublishAsync(cameraId, @event, rawPayload: null, observedAtUtc: observed, cancellationToken, reachedFeed);
    }
}
