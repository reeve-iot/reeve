namespace Reeve.Infrastructure.Cameras;

public enum CameraTransportObstacle
{
    Unknown,

    MediaPlaneNotConfigured,

    MediaPlaneTransportDisabled,
}

public interface ICameraTransportObstacles
{
    Task<CameraTransportObstacle> ForAsync(
        Guid pluginInstanceId,
        string deviceSourceId,
        CancellationToken cancellationToken);
}
