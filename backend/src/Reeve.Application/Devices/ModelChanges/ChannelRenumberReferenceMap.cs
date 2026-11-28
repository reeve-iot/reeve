using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices.ModelChanges;

public sealed class ChannelRenumberReferenceMap(Guid deviceId, IReadOnlyDictionary<ChannelRenumberKey, int?> renumbered,
    IReadOnlyList<CapabilityAvailabilityDescriptor?> perSource) : IDeviceReferenceMap
{
    public Guid? MapDevice(Guid oldDeviceId) => null;

    public (Guid DeviceId, string Key)? MapDeviceKey(Guid oldDeviceId, string key)
    {
        if (oldDeviceId != deviceId) return null;
        var probe = new DeviceReference("workflow", Guid.Empty, string.Empty, deviceId, key, null, null, DeviceReferenceKind.StateRead);
        var moved = ChannelRenumberRewritePlanner.Plan(deviceId, renumbered, perSource, [probe]);
        return moved.Count == 1 && moved[0].NewCapabilityKey is { } newKey ? (deviceId, newKey) : null;
    }
}
