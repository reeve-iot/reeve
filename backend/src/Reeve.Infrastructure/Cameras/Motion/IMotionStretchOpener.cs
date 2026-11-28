namespace Reeve.Infrastructure.Cameras.Motion;

internal interface IMotionStretchOpener
{
    Task OpenAsync(Guid cameraId, Guid stretchId, DateTimeOffset onset, DateTimeOffset arrival, CancellationToken cancellationToken);
}
