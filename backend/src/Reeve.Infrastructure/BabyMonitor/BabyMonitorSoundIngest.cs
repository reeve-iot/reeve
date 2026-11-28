using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed class BabyMonitorSoundIngest(
    IBabyMonitorCameraIndex index,
    IBabyMonitorSoundClaim claim,
    IBabyMonitorStream stream,
    ILogger<BabyMonitorSoundIngest> logger)
{
    public async Task OnEventAsync(DeviceEventSnapshot snapshot, CancellationToken ct)
    {
        if (!string.Equals(snapshot.EventType, DeviceEventTypeTokens.CameraSoundDetected, StringComparison.Ordinal)
            || SoundClassList.Normalise(snapshot.Payload.SoundClass) is not { } soundClass)
        {
            return;
        }

        var targets = (await index.GetAsync(ct).ConfigureAwait(false)).ProfilesFor(snapshot.LogicalDeviceId, soundClass);
        if (targets.Count == 0 || !await claim.TryClaimAsync(snapshot, ct).ConfigureAwait(false)) return;

        logger.LogDebug("Baby monitor sound detected for {ProfileCount} profile(s).", targets.Count);
        await stream.AppendSoundAsync(targets, snapshot.LogicalDeviceId, soundClass, snapshot.Payload.Confidence, ct).ConfigureAwait(false);
    }
}
