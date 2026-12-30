using Reeve.Application.Devices;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Devices;

public sealed class DeviceViewerSnapshotProvider : IDeviceViewerSnapshotProvider
{
    private readonly IConfigView<AccessState> _access;

    public DeviceViewerSnapshotProvider(IConfigView<AccessState> access)
    {
        ArgumentNullException.ThrowIfNull(access);
        _access = access;
    }

    public DeviceViewers? TryGetViewers(Guid logicalDeviceId) => _access.TryGet()?.ViewersOf(logicalDeviceId);

    public string? SenderNameShownTo(Guid viewerUserId, Guid? senderUserId) =>
        _access.TryGet()?.SenderNameShownTo(viewerUserId, senderUserId);
}
