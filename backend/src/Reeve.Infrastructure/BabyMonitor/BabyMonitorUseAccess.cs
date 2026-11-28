using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.BabyMonitor;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.BabyMonitor;

public enum BabyMonitorUseVerdict { Allowed, ProfileMissing, NotMember, NoCamera, CameraNotViewable }
public sealed record BabyMonitorUseResult(BabyMonitorUseVerdict Verdict, BabyMonitorProfile? Profile, EffectiveDeviceAccessResponse? CameraAccess);
public interface IBabyMonitorUseAccess
{
    Task<BabyMonitorUseResult> CheckAsync(Guid userId, Guid profileId, CancellationToken cancellationToken);
    Task<BabyMonitorUseVerdict> CheckAsync(Guid userId, Guid? cameraDeviceId, IReadOnlyCollection<Guid> activeMemberIds, CancellationToken cancellationToken);
}

public sealed class BabyMonitorUseAccess(ReeveDbContext db, DeviceAccessContextProvider accessContexts, ISystemClock clock) : IBabyMonitorUseAccess
{
    public async Task<BabyMonitorUseResult> CheckAsync(Guid userId, Guid profileId, CancellationToken cancellationToken)
    {
        var profile = await db.BabyMonitorProfiles.AsNoTracking().Include(item => item.Members).SingleOrDefaultAsync(item => item.Id == profileId, cancellationToken);
        if (profile is null) return new(BabyMonitorUseVerdict.ProfileMissing, null, null);
        var memberIds = profile.Members.Select(member => member.UserId).ToArray();
        var active = await db.Users.AsNoTracking().Where(user => memberIds.Contains(user.Id) && user.Status == UserStatus.Active).Select(user => user.Id).ToListAsync(cancellationToken);
        if (!active.Contains(userId)) return new(BabyMonitorUseVerdict.NotMember, profile, null);
        if (profile.CameraDeviceId is not { } cameraId || await IsRetiredAsync(cameraId, cancellationToken)) return new(BabyMonitorUseVerdict.NoCamera, profile, null);
        var context = await accessContexts.GetAsync(userId, cancellationToken);
        var access = DeviceAccessContextProvider.ResolveAccess(context, cameraId, clock.UtcNow);
        return new(access.CanView ? BabyMonitorUseVerdict.Allowed : BabyMonitorUseVerdict.CameraNotViewable, profile, access);
    }

    public async Task<BabyMonitorUseVerdict> CheckAsync(Guid userId, Guid? cameraDeviceId, IReadOnlyCollection<Guid> activeMemberIds, CancellationToken cancellationToken)
    {
        if (!activeMemberIds.Contains(userId)) return BabyMonitorUseVerdict.NotMember;
        if (cameraDeviceId is not { } cameraId || await IsRetiredAsync(cameraId, cancellationToken)) return BabyMonitorUseVerdict.NoCamera;
        var context = await accessContexts.GetAsync(userId, cancellationToken);
        return DeviceAccessContextProvider.ResolveAccess(context, cameraId, clock.UtcNow).CanView ? BabyMonitorUseVerdict.Allowed : BabyMonitorUseVerdict.CameraNotViewable;
    }

    private Task<bool> IsRetiredAsync(Guid cameraId, CancellationToken cancellationToken) =>
        db.LogicalDevices.AsNoTracking().AnyAsync(device => device.Id == cameraId && device.RetiredAtUtc != null, cancellationToken);
}
