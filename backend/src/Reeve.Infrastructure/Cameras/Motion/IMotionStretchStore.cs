namespace Reeve.Infrastructure.Cameras.Motion;

internal interface IMotionStretchStore
{
    Task<PtzQuietWindow?> GetPtzWindowAsync(Guid cameraId, CancellationToken cancellationToken);

    Task<MotionStretchRecord?> StartOrExtendAsync(Guid cameraId, MotionStretchRecord candidate, CancellationToken cancellationToken);

    Task ExtendDueAsync(Guid cameraId, Guid stretchId, DateTimeOffset expectedEnd, CancellationToken cancellationToken);

    Task RecordPtzSignalAsync(Guid cameraId, DateTimeOffset signalAt, DateTimeOffset quietUntil, DateTimeOffset now, CancellationToken cancellationToken);
}
