using Reeve.Application.Devices.Canonical;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Utility;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility;

public sealed class UtilityMeterReferenceSource(ReeveDbContext db) : IDeviceReferenceSource
{
    public const string ReferenceObjectType = "utility-meter";

    public string ObjectType => ReferenceObjectType;

    public async Task<IReadOnlyList<DeviceReference>> ReadForDeviceAsync(Guid deviceId, CancellationToken cancellationToken) =>
        await ToReferencesAsync(await db.UtilityMeters.AsNoTracking().Where(meter => meter.SourceDeviceId == deviceId)
            .ToListAsync(cancellationToken), cancellationToken);

    public Task<IReadOnlyList<Guid>> ReadCallersOfWorkflowAsync(Guid calleeWorkflowId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Guid>>([]);

    public async Task<IReadOnlyList<DeviceReference>> ReadForObjectsAsync(IReadOnlyCollection<Guid> objectIds, CancellationToken cancellationToken) =>
        await ToReferencesAsync(await db.UtilityMeters.AsNoTracking().Where(meter => objectIds.Contains(meter.Id))
            .ToListAsync(cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<DeviceReference>> ToReferencesAsync(IReadOnlyList<UtilityMeter> meters, CancellationToken cancellationToken)
    {
        var deviceIds = meters.Select(meter => meter.SourceDeviceId).Distinct().ToArray();
        var deviceTypes = await db.LogicalDevices.AsNoTracking().Where(device => deviceIds.Contains(device.Id))
            .ToDictionaryAsync(device => device.Id, device => device.DeviceType, cancellationToken);
        return Canonical(meters, deviceTypes);
    }

    internal static IReadOnlyList<DeviceReference> Canonical(IEnumerable<UtilityMeter> meters, IReadOnlyDictionary<Guid, string> deviceTypes) =>
        meters.Select(meter =>
        {
            var reference = DeviceModelReference.Bound($"metric:{meter.SourceProperty}");
            return deviceTypes.TryGetValue(meter.SourceDeviceId, out var type) && IsScannedMetric(type, meter.SourceProperty)
                ? new DeviceReference(ReferenceObjectType, meter.Id, reference, meter.SourceDeviceId, meter.SourceProperty,
                    null, null, DeviceReferenceKind.StateRead, ExpectedUnit: MeterUnits.TryGet(meter.Unit, out _) ? meter.Unit : null)
                : new DeviceReference(ReferenceObjectType, meter.Id, reference, meter.SourceDeviceId,
                    null, null, null, DeviceReferenceKind.Device);
        }).ToArray();

    private static bool IsScannedMetric(string deviceType, string key) =>
        !ChannelMemberKeys.TryParse(key, out _, out _, out _) && SceneActionReferenceSource.IsCanonicalKey(deviceType, key);
}
