namespace Reeve.Contracts.Cameras;

/// <summary>Thrown when a camera is already serving as much event media as it is allowed. Separate from the
/// viewer limit: event media has its own budget, so a notification link never costs the household its live view.</summary>
public sealed class CameraEventMediaLimitExceededException(Guid deviceId)
    : Exception($"Camera {deviceId} has reached its event-media limit.");
