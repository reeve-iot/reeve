using Orleans;

namespace Reeve.Infrastructure.BabyMonitor;

[Alias("reeve.babyMonitor.IBabyMonitorProfileGrain")]
internal interface IBabyMonitorProfileGrain : IGrainWithGuidKey
{
    [Alias("StartSession"), ResponseTimeout("00:00:02")]
    Task<BabyMonitorSessionStart> StartSessionAsync(Guid userId, string installationId);

    [Alias("Heartbeat"), ResponseTimeout("00:00:02")]
    Task<BabyMonitorRoomView?> HeartbeatAsync(Guid sessionId, Guid userId);

    [Alias("EndSession"), ResponseTimeout("00:00:02")]
    Task<BabyMonitorSessionEnd> EndSessionAsync(Guid sessionId, Guid userId);

    [Alias("GetSessions"), ResponseTimeout("00:00:02")]
    Task<BabyMonitorSession[]> GetSessionsAsync();

    [Alias("GetState"), ResponseTimeout("00:00:02")]
    Task<BabyMonitorRoomView> GetStateAsync();

    [Alias("Acknowledge"), ResponseTimeout("00:00:02")]
    Task<bool> AcknowledgeAsync(Guid episodeId, Guid userId);

    [Alias("TestAlert"), ResponseTimeout("00:00:02")]
    Task<BabyMonitorTestAlert> TestAlertAsync(Guid sessionId, Guid userId);

    [Alias("OnSound"), ResponseTimeout("00:00:02")]
    Task OnSoundAsync(Guid cameraId, string soundClass, double? confidence);

    [Alias("OnListening"), ResponseTimeout("00:00:02")]
    Task OnListeningAsync(Guid cameraId, string? soundClass);

    [Alias("ProfileChanged"), ResponseTimeout("00:00:02")]
    Task ProfileChangedAsync();
}
