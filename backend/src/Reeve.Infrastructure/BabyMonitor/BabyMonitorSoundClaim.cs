using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Devices;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.BabyMonitor;

public static class BabyMonitorSoundClaim
{
    public static readonly TimeSpan IdentifiedWindow = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan AnonymousWindow = TimeSpan.FromSeconds(BabyMonitorSoundClaimLimits.IdentitylessClaimWindowSeconds);

    public static (string Key, TimeSpan Window) For(DeviceEventSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!string.IsNullOrEmpty(snapshot.EventId)
            || !string.IsNullOrEmpty(snapshot.RawPayload)
            || snapshot.ObservedAtUtc is not null)
        {
            return (DeviceEventKey.Of(snapshot), IdentifiedWindow);
        }

        var soundClass = SoundClassList.Normalise(snapshot.Payload.SoundClass)?.ToLowerInvariant() ?? "-";
        return ($"noid:{snapshot.LogicalDeviceId:N}:{soundClass}", AnonymousWindow);
    }
}

public interface IBabyMonitorSoundClaim
{
    Task<bool> TryClaimAsync(DeviceEventSnapshot snapshot, CancellationToken ct);
}

public sealed class ClusterBabyMonitorSoundClaim(WindowClaim windows) : IBabyMonitorSoundClaim
{
    public const string Use = "babymonitor-sound";

    public Task<bool> TryClaimAsync(DeviceEventSnapshot snapshot, CancellationToken ct)
    {
        var (key, window) = BabyMonitorSoundClaim.For(snapshot);
        return windows.TryClaimAsync(Use, key, window, Use, ct);
    }
}
