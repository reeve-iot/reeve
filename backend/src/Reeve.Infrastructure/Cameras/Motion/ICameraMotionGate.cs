namespace Reeve.Infrastructure.Cameras.Motion;

internal interface ICameraMotionGate
{
    Task OnHeartbeatAsync(Guid logicalDeviceId, string? deviceType, DateTimeOffset? observedAtUtc, CancellationToken cancellationToken);
}
