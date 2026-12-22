using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.BackendCluster;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.BabyMonitor;

public interface IBabyMonitorListeningIngest
{
    Task OnListeningAsync(Guid cameraId, string? soundClass, CancellationToken ct);
}

public sealed partial class BabyMonitorSoundIngest(
    IBabyMonitorCameraIndex index,
    IBackendCluster cluster,
    ILogger<BabyMonitorSoundIngest> logger) : IBabyMonitorListeningIngest
{
    public const string ListeningEventType = "camera.listening";

    public async Task OnEventAsync(DeviceEventSnapshot snapshot, CancellationToken ct)
    {
        if (!string.Equals(snapshot.EventType, DeviceEventTypeTokens.CameraSoundDetected, StringComparison.Ordinal)
            || SoundClassList.Normalise(snapshot.Payload.SoundClass) is not { } soundClass)
        {
            return;
        }

        var cameraId = snapshot.LogicalDeviceId;
        var profiles = (await index.GetAsync(ct).ConfigureAwait(false)).ProfilesFor(cameraId, soundClass);
        if (profiles.Count == 0)
        {
            return;
        }

        LogSoundDetected(logger, profiles.Count);
        await TellAsync(profiles, grain => grain.OnSoundAsync(cameraId, soundClass, snapshot.Payload.Confidence), ct).ConfigureAwait(false);
    }

    public async Task OnListeningAsync(Guid cameraId, string? soundClass, CancellationToken ct)
    {
        var profiles = (await index.GetAsync(ct).ConfigureAwait(false)).ProfilesListeningTo(cameraId);
        var heard = SoundClassList.Normalise(soundClass);
        await TellAsync(profiles, grain => grain.OnListeningAsync(cameraId, heard), ct).ConfigureAwait(false);
    }

    private Task TellAsync(IReadOnlyList<Guid> profiles, Func<IBabyMonitorProfileGrain, Task> tell, CancellationToken ct) =>
        Task.WhenAll(profiles.Select(profileId => TellOneAsync(profileId, tell, ct)));

    private async Task TellOneAsync(Guid profileId, Func<IBabyMonitorProfileGrain, Task> tell, CancellationToken ct)
    {
        try
        {
            await tell(cluster.Grains.GetGrain<IBabyMonitorProfileGrain>(profileId)).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Baby monitor profile {ProfileId} did not take a sound report; the next report repeats it.", profileId);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Baby monitor sound detected for {ProfileCount} profile(s).")]
    private static partial void LogSoundDetected(ILogger logger, int profileCount);
}
