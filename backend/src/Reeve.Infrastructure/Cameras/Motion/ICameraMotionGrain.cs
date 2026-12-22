using Orleans;

namespace Reeve.Infrastructure.Cameras.Motion;

[Alias("reeve.camera.ICameraMotionGrain")]
internal interface ICameraMotionGrain : IGrainWithGuidKey
{
    [Alias("Heartbeat"), ResponseTimeout("00:00:02")]
    Task HeartbeatAsync(DateTimeOffset? observedAt);

    [Alias("SignalMoved"), ResponseTimeout("00:00:02")]
    Task SignalMovedAsync(DateTimeOffset movedAt, TimeSpan quietFor);

    [Alias("IsCounted"), ResponseTimeout("00:00:02")]
    Task<bool> IsCountedAsync();
}
