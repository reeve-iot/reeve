using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.BabyMonitor;

public sealed class BabyMonitorProfileReferenceSource(ReeveDbContext db) : IDeviceReferenceSource
{
    public const string ReferenceObjectType = "babymonitor";

    public string ObjectType => ReferenceObjectType;

    public async Task<IReadOnlyList<DeviceReference>> ReadForDeviceAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var profileIds = await db.BabyMonitorProfiles.AsNoTracking().Where(profile => profile.CameraDeviceId == deviceId)
            .Select(profile => profile.Id).ToListAsync(cancellationToken);
        return profileIds.Select(profileId => Camera(profileId, deviceId)).ToArray();
    }

    public Task<IReadOnlyList<Guid>> ReadCallersOfWorkflowAsync(Guid calleeWorkflowId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Guid>>([]);

    public async Task<IReadOnlyList<DeviceReference>> ReadForObjectsAsync(IReadOnlyCollection<Guid> objectIds, CancellationToken cancellationToken)
    {
        var cameras = await db.BabyMonitorProfiles.AsNoTracking().Where(profile => objectIds.Contains(profile.Id))
            .Select(profile => new { profile.Id, profile.CameraDeviceId }).ToListAsync(cancellationToken);
        return cameras.Where(item => item.CameraDeviceId.HasValue).Select(item => Camera(item.Id, item.CameraDeviceId!.Value)).ToArray();
    }

    private static DeviceReference Camera(Guid profileId, Guid deviceId) => new(ReferenceObjectType, profileId,
        DeviceModelReference.Bound("camera"), deviceId, null, null, null, DeviceReferenceKind.Device);
}
