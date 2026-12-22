using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Cameras.Motion;

internal interface IMotionEdgePublisher
{
    Task PublishAsync(Guid cameraId, MotionEdge edge, CancellationToken cancellationToken);
}

internal sealed class MotionEdgePublisher(DeviceEventEdgePublisher publisher) : IMotionEdgePublisher
{
    public Task PublishAsync(Guid cameraId, MotionEdge edge, CancellationToken cancellationToken)
    {
        var payload = new DeviceEventPayload { EventId = edge.StretchId.ToString("N") };
        var eventType = edge.Started ? DeviceEventTypeTokens.CameraMotionStarted : DeviceEventTypeTokens.CameraMotionStopped;
        var @event = new DeviceEventOccurredEvent(cameraId, eventType, payload, edge.At);
        return publisher.PublishAsync(cameraId, @event, rawPayload: null, observedAtUtc: edge.At, cancellationToken);
    }
}
