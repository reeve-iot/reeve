using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Devices;

public interface IPrivilegedDeviceCommandDispatcher
{
    Task<DeviceCommandResponse> SendCanonicalCommandBypassingAccessAsync(Guid actorUserId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken cancellationToken = default);
}
