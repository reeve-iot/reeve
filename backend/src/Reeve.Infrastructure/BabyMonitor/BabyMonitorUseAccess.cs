using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices;

namespace Reeve.Infrastructure.BabyMonitor;

public enum BabyMonitorUseVerdict { Allowed, ProfileMissing, NotMember, NoCamera, CameraNotViewable }
public interface IBabyMonitorUseAccess
{
    Task<BabyMonitorUseVerdict> CheckAsync(Guid userId, Guid profileId, CancellationToken cancellationToken);
}

public sealed class BabyMonitorUseAccess(
    IConfigView<BabyMonitorHousehold> households, DeviceAccessContextProvider accessContexts, ISystemClock clock) : IBabyMonitorUseAccess
{
    public async Task<BabyMonitorUseVerdict> CheckAsync(Guid userId, Guid profileId, CancellationToken cancellationToken)
    {
        if (households.Current.Find(profileId) is not { } profile) return BabyMonitorUseVerdict.ProfileMissing;
        if (!profile.Members.ContainsKey(userId)) return BabyMonitorUseVerdict.NotMember;
        if (profile.CameraDeviceId is not { } cameraId) return BabyMonitorUseVerdict.NoCamera;
        var context = await accessContexts.GetAsync(userId, cancellationToken);
        return DeviceAccessContextProvider.ResolveAccess(context, cameraId, clock.UtcNow).CanView
            ? BabyMonitorUseVerdict.Allowed
            : BabyMonitorUseVerdict.CameraNotViewable;
    }
}
