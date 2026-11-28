namespace Reeve.Contracts.Cameras;

/// <summary>Thrown when a camera already has as many viewers as it is allowed.</summary>
public sealed class CameraViewerLimitExceededException(Guid deviceId)
    : Exception($"Camera {deviceId} has reached its viewer limit.");
