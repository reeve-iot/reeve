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

    public async Task<IReadOnlyList<DeviceReference>> ReadForObjectAsync(Guid objectId, CancellationToken cancellationToken)
    {
        var cameraId = await db.BabyMonitorProfiles.AsNoTracking().Where(profile => profile.Id == objectId)
            .Select(profile => profile.CameraDeviceId).SingleOrDefaultAsync(cancellationToken);
        return cameraId is { } camera ? [Camera(objectId, camera)] : [];
    }

    private static DeviceReference Camera(Guid profileId, Guid deviceId) => new(ReferenceObjectType, profileId,
        DeviceModelReference.Bound("camera"), deviceId, null, null, null, DeviceReferenceKind.Device);
}
